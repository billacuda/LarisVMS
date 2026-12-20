using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using LarisVMS.Core;
using LarisVMS.Core.Auth;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Enums;
using LarisVMS.Core.Interfaces;
using LarisVMS.Core.Logging;
using LarisVMS.Core.Security;
using LarisVMS.Infrastructure.ActiveDirectory;
using LarisVMS.Infrastructure.Alerts;
using LarisVMS.Infrastructure.Alerts.Channels;
using LarisVMS.Infrastructure.Auth;
using LarisVMS.Infrastructure.Data;
using LarisVMS.Infrastructure.Email;
using LarisVMS.Infrastructure.Email.OAuth;
using LarisVMS.Infrastructure.Email.Providers;
using LarisVMS.Infrastructure.Repositories;
using LarisVMS.Infrastructure.Security;
using LarisVMS.Infrastructure.Services;
using LarisVMS.Onvif.Soap;
using LarisVMS.Relay;
using LarisVMS.Web.Auth;
using LarisVMS.Web.Health;
using LarisVMS.Web.Helpers;
using LarisVMS.Core.Localization;
using LarisVMS.Web.Localization;
using LarisVMS.Web.Middleware;
using LarisVMS.Web.Services;

// `LarisVMS.Web --version`: prints the version and exits (the package smoke test runs it).
if (args is ["--version"])
{
    Console.WriteLine(ReleaseCheckService.RunningVersion?.Split('+')[0] ?? "unknown");
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Self-hosted Kestrel, no IIS/ANCM in front — pins ContentRootPath to AppContext.BaseDirectory (among
// other SCM-friendly defaults) so relative paths (setup-generated.json, wwwroot, appsettings.*.json)
// resolve correctly under the Windows Service's own working directory. Must run before anything below
// that depends on content root. A no-op outside an actual Windows Service (e.g. local `dotnet run`).
builder.Host.UseWindowsService(o => o.ServiceName = "LarisVMS Web");
// The systemd counterpart (Type=notify readiness, journal-friendly console logging); a no-op outside a
// systemd unit. On Linux the unit file sets ASPNETCORE_ENVIRONMENT=Production itself.
builder.Host.UseSystemd();
// Belt-and-suspenders: install-web.ps1 sets ASPNETCORE_ENVIRONMENT=Production on the service's own
// registry Environment value (the primary mechanism — see install-web.ps1). This only fires if that's
// ever missing on an installed service; a local `dotnet run`/F5 session is never IsWindowsService(),
// so ordinary Development-mode local dev is unaffected.
if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService()
    && Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") is null)
    builder.Environment.EnvironmentName = Environments.Production;

// ── Log capture (M11) ────────────────────────────────────────────────────────
// Generic Host's default provider is console-only — invisible once the process isn't attached to a
// terminal (a Windows Service has no console anyone will ever see, the same reasoning LarisVMS.Node's
// own FileLoggerProvider registration already uses). Writes into ".\logs" (relative to
// AppContext.BaseDirectory — see LogPaths), proven writable by install-web.ps1 under this exact
// service identity, with an "app-" prefix. LogsRetentionService (registered below) sweeps files older
// than its retention window.
var webFileLogger = new FileLoggerProvider(
    LogPaths.AppLogsDirectory(builder.Configuration), "app", LogLevel.Information);
LarisVMS.Web.Services.WebLogLevel.Provider = webFileLogger;
builder.Logging.AddProvider(webFileLogger);
// Framework request-pipeline noise, the Hosting.Lifetime startup banner, and EF Core's per-statement
// SQL echo (the Logs page's "Executed DbCommand" flood) — hidden while the deployment-wide log level
// is Information or higher, back at Debug/Trace. Same treatment as the node/vision service.
var frameworkLogFilter = FrameworkLogFilter.HiddenUnlessDebug(webFileLogger);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting", frameworkLogFilter);
builder.Logging.AddFilter("Microsoft.AspNetCore.Routing", frameworkLogFilter);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", frameworkLogFilter);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", frameworkLogFilter);

// ── Configuration ────────────────────────────────────────────────────────────
// Holds only what the app needs before the database can be read: the connection string and
// branding. Everything else lives in the Settings table via ISettingsResolver. Written by the
// setup wizard (SetupService.MergeSetupJson), never committed to source control.
// An install configured before database passwords were protected has its password in plain text in
// the connection string; move it into Database:ProtectedPassword first (see DatabaseConfig).
// On Linux both setup-generated.json and appsettings.Production.json live in /etc/larisvms
// (LarisPaths.ConfigRoot), since the install folder is read-only to the service; on Windows they stay
// beside the program.
var setupGeneratedPath = LarisVMS.Core.LarisPaths.ConfigFile(builder.Environment.ContentRootPath, "setup-generated.json");
if (LarisVMS.Core.LarisPaths.ConfigRoot is { } configRoot)
    InsertAfterAppSettings(builder.Configuration, Path.Combine(configRoot, "appsettings.Production.json"));
try
{
    if (DatabaseConfig.ProtectPlaintextPassword(setupGeneratedPath))
        webFileLogger.CreateLogger("Startup").LogInformation("Moved the database password in setup-generated.json into protected storage.");
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
{
    webFileLogger.CreateLogger("Startup").LogWarning(ex, "Could not protect the database password in setup-generated.json: {Message}", ex.Message);
}
builder.Configuration.AddJsonFile(setupGeneratedPath, optional: true, reloadOnChange: true);

// ── Database ──────────────────────────────────────────────────────────────────
// Conditional registration: pre-setup there is no connection string yet, and the app must still
// boot so the wizard can run.
builder.Services.AddDbContext<ApplicationDbContext>((provider, options) =>
{
    // SQL Server or MariaDB (Database:Provider) — the provider-specific setup is in DatabaseProviderOps.
    var configuration = provider.GetRequiredService<IConfiguration>();
    var cs = DatabaseConfig.GetConnectionString(configuration);
    if (!string.IsNullOrWhiteSpace(cs))
    {
        DatabaseConfig.GetOps(configuration).Configure(options, cs);
        // Every query that trips FirstWithoutOrderByAndFilterWarning is an unfiltered read of a keyed
        // singleton settings table (EmailSettings, EntraSsoSettings) where the app already assumes
        // 0–1 rows — the nondeterministic-order case the warning guards against can't arise here.
        options.ConfigureWarnings(w => w.Ignore(CoreEventId.FirstWithoutOrderByAndFilterWarning));
    }
});

// ── Data Protection ───────────────────────────────────────────────────────────
// Protects auth cookies and, via SecretProtection, camera/SMB credentials and node media signing
// keys at rest. SetApplicationName is explicit rather than derived from the content root path, so
// moving/reinstalling the service to a new directory doesn't silently change the key isolation scope.
// install-web.ps1 excludes this folder from its copy — see install-web.ps1 and the README's
// "Data at rest" section.
//
// Deliberately still "Rcordr" — never renamed to "NidusVMS" and not renamed to "LarisVMS" either:
// this string is the key-ring isolation discriminator, not a display name — it's baked into every
// existing encrypted value (camera/SMB credentials, node media signing keys), and changing it makes
// all of that permanently undecryptable (confirmed live: CryptographicException "The payload was
// invalid" the moment this got swept by the project's earlier Rcordr->NidusVMS rename along with
// everything else). Applies equally to the current NidusVMS->LarisVMS rename. No user ever sees this
// string. If it's ever changed, every already-encrypted value needs re-encrypting first — not a
// find-and-replace.
var dataProtectionPath = Path.Combine(LarisVMS.Core.LarisPaths.DataRoot, "keys");
EnsureWritableDirectory(dataProtectionPath);
// The key ring folder is locked down now, before the key ring is first written; the rest of the
// data folder follows in the background below.
if (LarisVMS.Core.Security.LocalDataAcl.SecureFolder(dataProtectionPath) is { } keysAclError)
    webFileLogger.CreateLogger("Startup").LogWarning("Could not restrict access to {Path}: {Error}", dataProtectionPath, keysAclError);

// %ProgramData%\LarisVMS (key ring, node builds, certificates) and the config files next to the
// program that can hold passwords: SYSTEM, Administrators, and this service only. In the background,
// since the first run after an upgrade can take a while on a large folder.
_ = Task.Run(() =>
{
    var aclLogger = webFileLogger.CreateLogger("Startup");
    if (LarisVMS.Core.Security.LocalDataAcl.SecureRoot() is { } rootError)
        aclLogger.LogWarning("Could not restrict access to {Path}: {Error}", LarisVMS.Core.Security.LocalDataAcl.Root, rootError);
    foreach (var file in new[] { "setup-generated.json", "appsettings.Production.json" })
    {
        var path = LarisVMS.Core.LarisPaths.ConfigFile(builder.Environment.ContentRootPath, file);
        if (LarisVMS.Core.Security.LocalDataAcl.ProtectFile(path) is { } fileError)
            aclLogger.LogWarning("Could not restrict access to {Path}: {Error}", path, fileError);
    }
});

var dpBuilder = builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionPath))
    .SetApplicationName("Rcordr");

if (OperatingSystem.IsWindows())
{
#pragma warning disable CA1416
    dpBuilder.ProtectKeysWithDpapi(protectToLocalMachine: true);
#pragma warning restore CA1416
}

// A year rather than the 30-day default, so a browser that has seen the site over HTTPS keeps
// refusing plain HTTP for it. Subdomains aren't included: other things on the same domain may not
// have certificates.
builder.Services.AddHsts(o => o.MaxAge = TimeSpan.FromDays(365));

// ── Rate limits ───────────────────────────────────────────────────────────────
// Sign-in and registration attempts per client address; test notifications and new exports per
// person. Anything over gets 429.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    static System.Threading.RateLimiting.FixedWindowRateLimiterOptions PerMinute(int permits) =>
        new() { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 };
    o.AddPolicy("sign-in", ctx => HttpMethods.IsPost(ctx.Request.Method)
        ? System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(LarisVMS.Web.Services.SignInThrottle.AddressKey(ctx.Connection.RemoteIpAddress), _ => PerMinute(10))
        : System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter(""));
    o.AddPolicy("register", ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(LarisVMS.Web.Services.SignInThrottle.AddressKey(ctx.Connection.RemoteIpAddress), _ => PerMinute(10)));
    // CSP reports get their own budget: browsers behind one address (an office NAT) sending reports
    // shouldn't use up the one node and proxy registration shares.
    o.AddPolicy("csp-report", ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(LarisVMS.Web.Services.SignInThrottle.AddressKey(ctx.Connection.RemoteIpAddress), _ => PerMinute(30)));
    o.AddPolicy("per-user", ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.ActorId() ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "",
            _ => PerMinute(20)));
});

// ── Identity ──────────────────────────────────────────────────────────────────
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
    {
        options.Password.RequireDigit = false;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequireUppercase = false;
        // Length over complexity rules; applies to new and changed passwords.
        options.Password.RequiredLength = 12;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        // A cap for guessing spread over many addresses: SignInThrottle stops a single address after
        // 5 wrong tries without locking the person out everywhere. Wrong codes and passwords given
        // while signed in (Confirm, Change password, Two-factor) count toward it too.
        options.Lockout.MaxFailedAccessAttempts = 20;
        options.Lockout.AllowedForNewUsers = true;
        // AD accounts use their sAMAccountName as UserName, which may contain spaces and other
        // characters Identity's default allow-list rejects. Empty disables the check; local accounts
        // are still email addresses.
        options.User.AllowedUserNameCharacters = string.Empty;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders()
    // Authenticator codes that can't be used twice (replaces the default "Authenticator" provider).
    .AddTokenProvider<LarisVMS.Web.Auth.SingleUseAuthenticatorTokenProvider>(TokenOptions.DefaultAuthenticatorProvider)
    .AddErrorDescriber<LocalizedIdentityErrorDescriber>()
    .AddPasswordValidator<LarisVMS.Web.Services.CommonPasswordValidator>()
    .AddDefaultUI()
    // Asks Active Directory sign-ins for the two-factor code too. After AddDefaultUI, which registers
    // the plain SignInManager again: the last registration wins, and LarisSignInManager is resolved
    // through it (IdentityRegistrationTests).
    .AddSignInManager<LarisVMS.Web.Auth.LarisSignInManager>();

// The cookie property holding when the user actually signed in (session lifetime is measured from it).
const string SignedInAtKey = ".larisvms.signedInUtc";

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Identity/Account/Login";
    options.AccessDeniedPath = "/Identity/Account/AccessDenied";
    // The real per-user session cutoff is now the per-role setting enforced in OnValidatePrincipal
    // below, not this value — this is only the outer ceiling the cookie itself will never exceed
    // regardless of what any role is configured for: a year, the same as a role set to 0.
    // SlidingExpiration still renews it on activity, same as before.
    options.ExpireTimeSpan = TimeSpan.FromDays(SessionLifetimePolicy.LongestDays);
    options.SlidingExpiration = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;

    // The moment of signing in, kept with the cookie: the cookie's own issue time moves every time it
    // is renewed (including the security-stamp refresh every 30 minutes), so the per-role session
    // limit below would otherwise only ever measure idle time. A re-sign-in that keeps the
    // properties (role changes) keeps the original time.
    options.Events.OnSigningIn = async ctx =>
    {
        ctx.Properties.Items.TryAdd(SignedInAtKey, DateTimeOffset.UtcNow.ToString("o"));
        // A new sign-in starts a session; a re-sign-in that keeps the properties keeps its session.
        var userId = ctx.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (userId is not null && !ctx.Properties.Items.ContainsKey(UserSessionService.CookieItem))
        {
            var started = await ctx.HttpContext.RequestServices.GetRequiredService<UserSessionService>().StartAsync(userId, ctx.HttpContext);
            ctx.Properties.Items[UserSessionService.CookieItem] = started.Id.ToString();
            ctx.HttpContext.Items[UserSessionService.RequestItem] = started.Id;
            ctx.HttpContext.Items[UserSessionService.RequestRowItem] = started;
        }
    };

    options.Events.OnSignedIn = async ctx =>
    {
        var audit = ctx.HttpContext.RequestServices.GetService<IAuditService>();
        if (audit is null) return;
        var userId = ctx.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var userName = ctx.Principal?.Identity?.Name;
        var ip = ctx.HttpContext.Connection.RemoteIpAddress?.ToString();
        await audit.LogAsync("Login.Success", userId, userName, ip);
    };

    options.Events.OnSigningOut = async ctx =>
    {
        var userId = ctx.HttpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (userId is not null && UserSessionService.Current(ctx.HttpContext) is { } endingSession)
            await ctx.HttpContext.RequestServices.GetRequiredService<UserSessionService>().EndAsync(endingSession, userId);

        var audit = ctx.HttpContext.RequestServices.GetService<IAuditService>();
        if (audit is null) return;
        var userName = ctx.HttpContext.User.Identity?.Name;
        var ip = ctx.HttpContext.Connection.RemoteIpAddress?.ToString();
        await audit.LogAsync("Logout", userId, userName, ip);
    };

    // ── Per-role session lifetime (M14) ─────────────────────────────────────
    // AddIdentity() already registered its own OnValidatePrincipal (SecurityStampValidator —
    // re-validates the ticket periodically and signs a user out everywhere their password/security
    // stamp changes). Configure<CookieAuthenticationOptions> delegates apply in registration order
    // against the *same* Events instance, so naively assigning options.Events.OnValidatePrincipal
    // here would silently replace Identity's own handler rather than add to it — captured first and
    // chained instead, so both run. RejectPrincipal() sets ctx.Principal back to null, which is what
    // lets this check for "did the security-stamp check already reject this ticket" after calling it.
    var previousValidatePrincipal = options.Events.OnValidatePrincipal;
    options.Events.OnValidatePrincipal = async ctx =>
    {
        if (previousValidatePrincipal is not null) await previousValidatePrincipal(ctx);
        if (ctx.Principal is null) return; // already rejected by the security-stamp check above

        var db = ctx.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
        var userId = ctx.Principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

        // A disabled or deleted user is signed out on their very next request — the security-stamp
        // check above only re-validates every 30 minutes. "Disabled" is the indefinite lockout the
        // Users page and AD sync set, not the 15-minute failed-password lockout: someone mistyping
        // another user's password five times shouldn't sign that user out.
        if (userId is not null)
        {
            var disabledAfter = DateTimeOffset.UtcNow.AddYears(100);
            var account = await db.Users.Where(u => u.Id == userId)
                .Select(u => new { u.LockoutEnd }).FirstOrDefaultAsync();
            if (account is null || account.LockoutEnd > disabledAfter)
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                return;
            }
        }

        // Measured from the actual sign-in (see OnSigningIn); a cookie from before that existed falls
        // back to its issue time.
        var issuedUtc = ctx.Properties.Items.TryGetValue(SignedInAtKey, out var signedInRaw)
            && DateTimeOffset.TryParse(signedInRaw, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var signedIn)
            ? signedIn
            : ctx.Properties.IssuedUtc;
        // No time to measure the session's age against: sign in again rather than never expire.
        if (issuedUtc is null)
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
            return;
        }

        // The server's own record of this session (UserSessionService): gone means signed out from
        // the Sessions page, by an admin, or by a password change elsewhere.
        var sessions = ctx.HttpContext.RequestServices.GetRequiredService<UserSessionService>();
        var nowUtc = DateTime.UtcNow;
        LarisVMS.Core.Entities.UserSession? session = null;
        if (userId is not null)
        {
            if (ctx.Properties.Items.TryGetValue(UserSessionService.CookieItem, out var sessionRaw) && Guid.TryParse(sessionRaw, out var sessionId))
            {
                session = await sessions.FindAsync(sessionId, userId);
                if (session is null)
                {
                    ctx.RejectPrincipal();
                    await ctx.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                    return;
                }
            }
            else
            {
                // Signed in before sessions were tracked: tracked from now on (admin pages ask for
                // the password first, since this isn't a fresh sign-in).
                session = await sessions.StartAsync(userId, ctx.HttpContext, issuedUtc.Value.UtcDateTime, confirmed: false);
                sessionId = session.Id;
                ctx.Properties.Items[UserSessionService.CookieItem] = sessionId.ToString();
                ctx.ShouldRenew = true;
            }
            ctx.HttpContext.Items[UserSessionService.RequestItem] = sessionId;
            ctx.HttpContext.Items[UserSessionService.RequestRowItem] = session;
        }

        var roleNames = ctx.Principal.FindAll(System.Security.Claims.ClaimTypes.Role)
            .Select(c => c.Value).ToList();

        var settings = ctx.HttpContext.RequestServices.GetRequiredService<ISettingsResolver>();

        var roleIds = roleNames.Count == 0 ? [] : await db.Roles.Where(r => roleNames.Contains(r.Name!)).Select(r => r.Id).ToListAsync();
        var hoursPerRole = new List<int>();
        foreach (var roleId in roleIds)
            hoursPerRole.Add(await settings.GetAsync(SessionLifetimePolicy.SettingKey(roleId), SessionLifetimePolicy.DefaultHours));
        // A user with no roles gets the default lifetime, not a session that never ends.
        if (hoursPerRole.Count == 0) hoursPerRole.Add(SessionLifetimePolicy.DefaultHours);

        var window = SessionLifetimePolicy.EffectiveWindow(hoursPerRole);
        if (SessionLifetimePolicy.HasExpired(issuedUtc.Value, DateTimeOffset.UtcNow, window))
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
            return;
        }

        if (session is not null)
        {
            var idleMinutes = new List<int>();
            foreach (var roleId in roleIds)
                idleMinutes.Add(await settings.GetAsync(SessionIdlePolicy.SettingKey(roleId), 0));
            if (SessionIdlePolicy.IsIdle(session.LastSeenUtc, nowUtc, SessionIdlePolicy.EffectiveTimeout(idleMinutes)))
            {
                await sessions.EndAsync(session.Id, userId!);
                await ctx.HttpContext.RequestServices.GetRequiredService<IAuditService>().LogAsync("Logout.Idle", userId,
                    ctx.Principal.Identity?.Name, ctx.HttpContext.Connection.RemoteIpAddress?.ToString(), $"Last active {session.LastSeenUtc:yyyy-MM-dd HH:mm} UTC");
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                return;
            }
            if (nowUtc - session.LastSeenUtc >= UserSessionService.TouchInterval
                && SessionIdlePolicy.IsActivity(ctx.HttpContext.Request.Method, ctx.HttpContext.Request.Path))
                await sessions.TouchAsync(session.Id, nowUtc);
        }

        // Roles/permissions overhaul, pass 5: RoleAssignmentExpirySweepService only runs once a
        // minute — a user whose own session also happened to expire around the same time could
        // otherwise re-log in and have a fresh cookie minted with a role that's already past its
        // ExpiresAtUtc but hasn't been swept yet. This narrows that window from "up to one sweep
        // interval" to "the very next request": a full sign-out rather than surgically dropping just
        // the one expired role claim, matching this handler's own existing all-or-nothing shape above.
        if (userId is not null &&
            await db.RoleAssignmentExpiries.AnyAsync(e => e.UserId == userId && roleIds.Contains(e.RoleId) && e.ExpiresAtUtc <= DateTime.UtcNow))
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        }
    };
});

// ── Entra ID sign-in (M20 pass 3) ───────────────────────────────────────────────
// Registered unconditionally — AddIdentity() already made IdentityConstants.ApplicationScheme (the
// cookie) the default authenticate/challenge scheme, so adding this external scheme here doesn't
// change what an ordinary password sign-in does. Real per-request options (Authority/ClientId/
// ClientSecret) come from EntraOidcOptionsConfigurator, not the callback below — left mostly blank
// here since AddOpenIdConnect requires *a* configure delegate even when the real one is supplied via
// IConfigureNamedOptions<T>. Login.cshtml's own override decides whether to actually offer the "Sign
// in with Microsoft" button (EntraSsoSettings.IsEnabled), independent of this registration existing.
builder.Services.AddAuthentication()
    .AddOpenIdConnect(EntraOidcOptionsConfigurator.SchemeName, _ => { })
    // Google sign-in: same pattern, options from GoogleOidcOptionsConfigurator (GoogleSsoSettings).
    .AddOpenIdConnect(GoogleOidcOptionsConfigurator.SchemeName, _ => { });
// Registered as IConfigureOptions<T>, not IConfigureNamedOptions<T> — OptionsFactory<T>'s
// constructor only takes IEnumerable<IConfigureOptions<T>> from DI, and the container resolves by
// the exact registered service type, not by every interface the implementation happens to satisfy.
// Registering under IConfigureNamedOptions<T> (as this line originally did) meant the factory's DI
// resolution never found this configurator at all — Configure() silently never ran, ClientId stayed
// at OpenIdConnectOptions' own null default, and RemoteAuthenticationOptions.Validate() then threw
// on every single request (AuthenticationMiddleware builds every IAuthenticationRequestHandler
// scheme, OIDC included, to check whether it owns the current request path) — confirmed live as an
// unhandled ArgumentNullException on 'ClientId' on every page load, not just a sign-in attempt.
builder.Services.AddSingleton<IConfigureOptions<OpenIdConnectOptions>, EntraOidcOptionsConfigurator>();
builder.Services.AddSingleton<IConfigureOptions<OpenIdConnectOptions>, GoogleOidcOptionsConfigurator>();

// ── Authorization / RBAC ──────────────────────────────────────────────────────
builder.Services.AddAuthorizationBuilder()
    // Anything without its own policy needs a signed-in user, so a page or endpoint that forgets one
    // is closed rather than public. The few public ones say AllowAnonymous (sign-in, setup, health,
    // the app manifest, the error page, and the node/proxy APIs, which authenticate themselves).
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    // "Administrator" renamed to "Super Admin" by the roles/permissions overhaul (see
    // RoleSeedService) — this policy is currently unreferenced anywhere, but kept correct so it
    // doesn't silently break the day something wires it up.
    .AddPolicy("AdministratorOnly", policy => policy.RequireRole("Super Admin"));
builder.Services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();
// Resolves any "{Resource}.{Action}" policy name (e.g. "Cameras.Edit") on the fly, instead of
// requiring every resource × action combination in the RBAC matrix to be individually registered
// with AddPolicy above.
builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();

// ── Application services ──────────────────────────────────────────────────────
builder.Services.AddScoped(typeof(IRepository<>), typeof(Repository<>));
builder.Services.AddScoped<ISetupService, SetupService>();
builder.Services.AddScoped<UserSessionService>();
builder.Services.AddSingleton(_ => new SignInThrottle(TimeProvider.System));
builder.Services.AddSingleton<SetupToken>();
builder.Services.AddScoped<IRoleSeedService, RoleSeedService>();
builder.Services.AddScoped<ICameraGroupSeedService, CameraGroupSeedService>();
builder.Services.AddScoped<IPermissionService, PermissionService>();
builder.Services.AddScoped<IAuditService, AuditService>();
builder.Services.AddScoped<ISettingsResolver, SettingsResolver>();
builder.Services.AddScoped<IUserPreferenceService, UserPreferenceService>();
builder.Services.AddScoped<ICameraAccessService, CameraAccessService>();
builder.Services.AddScoped<ICameraDiscoveryService, CameraDiscoveryService>();
builder.Services.AddScoped<ICameraService, CameraService>();
// Cameras added by RTSP URL: Test stream and their probe (an RTSP DESCRIBE; no ffmpeg on the server).
builder.Services.AddSingleton<IRtspProbe, LarisVMS.Infrastructure.Rtsp.RtspProbe>();
builder.Services.AddScoped<ICameraGroupService, CameraGroupService>();
builder.Services.AddScoped<INodeService, NodeService>();
builder.Services.AddScoped<IFaceService, FaceService>();
builder.Services.AddScoped<INodeBuildService, NodeBuildService>();
builder.Services.AddScoped<IBundledBuildRegistrar, BundledBuildRegistrar>();
// Failover plan phase 2: standalone relay tier.
builder.Services.AddScoped<IProxyService, ProxyService>();
builder.Services.AddScoped<IViewService, ViewService>();
builder.Services.AddScoped<IViewAccessService, ViewAccessService>();
// Shared between Views/Play and Live/Index (which renders the same view content directly instead
// of redirecting to Views/Play — see PlayViewModelBuilder's own doc comment).
builder.Services.AddScoped<LarisVMS.Web.Pages.Views.PlayViewModelBuilder>();
builder.Services.AddScoped<ITimelineService, TimelineService>();
builder.Services.AddSingleton<DetectedObjectCategoryColorCache>();
// Failover plan phase 1: direct-to-node streaming.
builder.Services.AddScoped<LarisVMS.Web.Services.MediaRoutingService>();
builder.Services.AddSingleton<LarisVMS.Web.Services.MediaRelayMetrics>();
builder.Services.AddSingleton<LarisVMS.Web.Middleware.ClientEndpointCspCache>();
builder.Services.AddScoped<LarisVMS.Web.Security.CspNonce>();
builder.Services.AddSingleton<LarisVMS.Web.Security.CspReports>();
builder.Services.AddSingleton<LarisVMS.Web.Services.DetectionModelDistributor>();
builder.Services.AddSingleton<LarisVMS.Web.Services.NodeControlClient>();
builder.Services.AddSingleton<LarisVMS.Web.Services.HelpContentService>();
builder.Services.AddSingleton<LarisVMS.Web.Services.VisionNativeDistributor>();
builder.Services.AddScoped<IZoneService, ZoneService>();
builder.Services.AddScoped<ISpeedTrapService, SpeedTrapService>();
builder.Services.AddScoped<SpeedRollupService>();
builder.Services.AddScoped<SceneHeatRollupService>();
builder.Services.AddScoped<PersonActivityRollupService>();
// Tamper evidence: the signing key, segment hash chains, and signed export manifests.
builder.Services.AddScoped<ISigningKeyService, SigningKeyService>();
builder.Services.AddScoped<IFootageKeyService, FootageKeyService>();
builder.Services.AddScoped<SegmentChainService>();
builder.Services.AddScoped<ExportManifestBuilder>();
builder.Services.AddScoped<ExportPackageBuilder>();
builder.Services.AddHostedService<LarisVMS.Web.Services.ChainCheckpointService>();
builder.Services.AddScoped<IEventTagRuleService, EventTagRuleService>();
builder.Services.AddScoped<IScheduleWindowService, ScheduleWindowService>();
builder.Services.AddScoped<IExportService, ExportService>();
builder.Services.AddScoped<IBackupService, BackupService>();
builder.Services.AddScoped<IDashboardService, DashboardService>();
builder.Services.AddScoped<ITalkRecordingService, TalkRecordingService>();
builder.Services.AddScoped<IActivityService, ActivityService>();
builder.Services.AddScoped<IMapService, MapService>();
builder.Services.AddScoped<ActivityRollupService>();
builder.Services.AddSingleton<LarisVMS.Web.Services.TalkSessionRegistry>();
// DashboardWidgetService shares its system-wide inputs across every viewer's poll through this cache.
builder.Services.AddMemoryCache();
// Every API timestamp goes out as UTC with a "Z" — see UtcDateTimeJsonConverter for the local-time
// display bug this prevents.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new UtcDateTimeJsonConverter()));
builder.Services.AddScoped<IDashboardWidgetService, DashboardWidgetService>();
builder.Services.AddScoped<IBrandingService, BrandingService>();
builder.Services.AddScoped<IEventColorService, EventColorService>();
builder.Services.AddScoped<IPtzService, PtzService>();
builder.Services.AddScoped<ICameraDeviceSettingsService, CameraDeviceSettingsService>();
builder.Services.AddScoped<IBookmarkService, BookmarkService>();
builder.Services.AddScoped<IEvidenceLockService, EvidenceLockService>();
builder.Services.AddScoped<IManualRecordingService, ManualRecordingService>();

// Personal notifications (browser and email) for alert-rule subscribers. NotificationHub holds the open
// tabs' event streams (the on-premises transport); FcmClient caches its OAuth token, so both are
// singletons. The "push" client talks to browser vendors' push services and Firebase.
builder.Services.AddSingleton<NotificationHub>();
// Web Push endpoints come from users' browsers, so this client only reaches public addresses.
builder.Services.AddHttpClient("push", client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(LarisVMS.Infrastructure.Security.OutboundGuard.PublicOnlyHandler);
builder.Services.AddSingleton(sp => new LarisVMS.Infrastructure.Notifications.FcmClient(
    () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("push")));
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<IApiKeyService, ApiKeyService>();
builder.Services.AddSingleton<UserConnectionRegistry>();
builder.Services.AddScoped<UserDisableService>();
// Active Directory sign-in and group → role sync.
builder.Services.AddSingleton<IActiveDirectoryService, ActiveDirectoryService>();
builder.Services.AddScoped<ActiveDirectoryUserSync>();
builder.Services.AddSingleton<ActiveDirectorySyncTrigger>();

// Roles/permissions overhaul, pass 4: PTZ priority arbitration. PtzArbitrationService is a
// singleton — one shared in-process hold table per camera, not per-request state (see its own doc
// comment) — while PtzPriorityResolver stays scoped like every other DbContext-backed service here.
builder.Services.AddSingleton<IPtzArbitrationService, PtzArbitrationService>();
builder.Services.AddScoped<IPtzPriorityResolver, PtzPriorityResolver>();

// ── Email (M15 pass 1) ───────────────────────────────────────────────────────
// One IEmailProvider per EmailProviderType, resolved by EmailProviderFactory — ported from rsolva's
// provider-strategy shape. Only Smtp is implemented so far; Graph/Gmail are later M15 passes.
builder.Services.AddScoped<IEmailProvider, SmtpEmailProvider>();
builder.Services.AddScoped<IEmailProvider, GraphEmailProvider>();
builder.Services.AddScoped<IEmailProvider, GmailEmailProvider>();
builder.Services.AddScoped<EmailProviderFactory>();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<IOAuthConnectProvider, GoogleOAuthConnectProvider>();
builder.Services.AddScoped<OAuthConnectProviderFactory>();

// ── Alerting (M15 pass 4) ─────────────────────────────────────────────────────
builder.Services.AddScoped<IAlertChannelSender, EmailAlertChannelSender>();
builder.Services.AddScoped<IAlertChannelSender, WebhookAlertChannelSender>();
builder.Services.AddScoped<IAlertChannelSender, NtfyAlertChannelSender>();
builder.Services.AddScoped<IAlertChannelSender, PushoverAlertChannelSender>();
builder.Services.AddScoped<IAlertChannelSender, SlackAlertChannelSender>();
builder.Services.AddScoped<IAlertChannelSender, TeamsAlertChannelSender>();
builder.Services.AddScoped<AlertChannelSenderFactory>();

// Must stay the first hosted service: migrations and seeds finish before anything else starts
// (hosted services start in registration order, and before Kestrel) — see StartupDatabaseTasks.
builder.Services.AddHostedService<StartupDatabaseTasks>();
// First Web-tier BackgroundService — see ExportJobDispatcher's own doc comment for why exports
// needed one instead of a synchronous per-camera download.
builder.Services.AddHostedService<ExportJobDispatcher>();
builder.Services.AddHostedService<BackupHostedService>();
builder.Services.AddHostedService<LogsRetentionService>();
builder.Services.AddHostedService<AuditLogRetentionService>();
builder.Services.AddHostedService<AuditSyslogForwarder>();
builder.Services.AddHostedService<CameraCertificatePinService>();
builder.Services.AddHostedService<NodeTlsService>();
builder.Services.AddHostedService<CameraReprobeService>();
builder.Services.AddHostedService<AlertEvaluatorService>();
// Detection alerts and Home Assistant: NodeService publishes each recorded AI detection and motion
// span to IDetectionEventSink, which hands it to both; each queues it and works on its own task.
builder.Services.AddSingleton<DetectionAlertService>();
builder.Services.AddSingleton<LarisVMS.Web.Services.HomeAssistant.HomeAssistantBridge>();
builder.Services.AddSingleton<IDetectionEventSink>(sp => new DetectionEventFanOut(
    sp.GetRequiredService<DetectionAlertService>(), sp.GetRequiredService<LarisVMS.Web.Services.HomeAssistant.HomeAssistantBridge>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<DetectionAlertService>());
// Faces: NodeService hands each recorded face to FaceClusteringService (grouping into people), which
// then hands it to DetectionAlertService for face alerts.
builder.Services.AddSingleton<FaceClusteringService>();
builder.Services.AddSingleton<IFaceEventSink>(sp => sp.GetRequiredService<FaceClusteringService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<FaceClusteringService>());
// A new face recognizer: reference faces are recognized again through a node so people carry over.
builder.Services.AddSingleton<FaceReembedService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FaceReembedService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<LarisVMS.Web.Services.HomeAssistant.HomeAssistantBridge>());
builder.Services.AddHostedService<BookmarkRetentionService>();
builder.Services.AddHostedService<ExportRetentionService>();
builder.Services.AddHostedService<MotionSpanRetentionService>();
builder.Services.AddHostedService<DatabaseMaintenanceService>();
builder.Services.AddHostedService<ActivityRollupBackgroundService>();
builder.Services.AddHostedService<RoleAssignmentExpirySweepService>();
builder.Services.AddHostedService<EvidenceLockSweepService>();
builder.Services.AddHostedService<ActiveDirectorySyncService>();
builder.Services.AddHostedService<LarisVMS.Web.Services.WebLogLevelInitializer>();
// Failover plan phase 2: poll each media proxy's /health and write MediaProxy.Healthy.
builder.Services.AddHostedService<LarisVMS.Web.Services.ProxyHealthMonitor>();
// Failover plan phase 3: the recording-failover quorum engine — the only writer of Node.FailoverState.
builder.Services.AddHostedService<LarisVMS.Web.Services.RecordingFailoverService>();
// Daily check for a newer LarisVMS release, for the admins' top-bar notice. Off in Settings → Node defaults.
builder.Services.AddSingleton<ReleaseCheckState>();
builder.Services.AddHostedService<ReleaseCheckService>();

// ── ONVIF HTTP client ────────────────────────────────────────────────────────
// CameraService takes a Func<HttpClient> rather than IHttpClientFactory directly so
// LarisVMS.Infrastructure doesn't need a package reference just for the factory interface — Web
// already has it via the ASP.NET Core shared framework and resolves it here.
//
// Connections go through OutboundGuard.CameraHandler, which refuses cloud metadata addresses so the
// camera pages can't be used to reach them.
//
// Certificate validation is disabled for this client only. LAN ONVIF cameras that support HTTPS
// almost universally use a self-signed certificate generated by the device itself — there is no CA
// infrastructure for them to use, so standard chain validation rejects every one of them
// unconditionally, not just misconfigured ones. This client is never used for anything but talking
// to cameras the user has explicitly added by IP/hostname on their own network, so the usual
// MITM concern a browser's cert warning protects against doesn't apply here the same way. Scoped
// narrowly to this named client so it can't accidentally weaken TLS for any other outbound call.
// Requests to recorder nodes (media, exports, control): plain HTTP on the node's LAN port, or, for a
// node with encrypted connections on, HTTPS to its pinned certificate (NodeTlsTargets).
builder.Services.AddHttpClient(LarisVMS.Core.Security.NodeTlsTargets.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => LarisVMS.Core.Security.NodeTlsTargets.Shared.CreateHandler());
builder.Services.AddHttpClient("onvif", client => { client.Timeout = TimeSpan.FromSeconds(8); client.MaxResponseContentBufferSize = LarisVMS.Onvif.Soap.SafeXml.MaxCharacters; })
    .ConfigurePrimaryHttpMessageHandler(LarisVMS.Infrastructure.Security.OutboundGuard.CameraHandler);
builder.Services.AddScoped<Func<HttpClient>>(sp =>
    () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("onvif"));

// The "Test connection" button on the AI-detection settings page — a short timeout so an operator
// typing a wrong address gets a fast "unreachable" rather than a 100s hang. Only ever used to probe
// an operator-entered LAN inference service (GET /healthz + /v1/models).
// Loopback stays allowed (an inference service is often bound to it); link-local, where cloud
// metadata services answer, doesn't.
builder.Services.AddHttpClient(LarisVMS.Web.Services.ExternalInferenceProbe.HttpClientName,
    client => client.Timeout = TimeSpan.FromSeconds(5))
    .ConfigurePrimaryHttpMessageHandler(LarisVMS.Infrastructure.Security.OutboundGuard.NoLinkLocalHandler);
builder.Services.AddSingleton<LarisVMS.Web.Services.ExternalInferenceProbe>();
// The new-version check: GitHub's API needs a User-Agent, and that is all this request identifies.
builder.Services.AddHttpClient(ReleaseCheckService.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd($"LarisVMS/{ReleaseCheckService.RunningVersion?.Split('+')[0] ?? "unknown"}");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
});

// ── Health checks ─────────────────────────────────────────────────────────────
builder.Services.AddHealthChecks()
    .AddCheck<DbHealthCheck>("database", failureStatus: HealthStatus.Unhealthy);

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AllowAnonymousToFolder("/Setup");
})
    // [Display] names and validation messages are language keys.
    .AddDataAnnotationsLocalization(options =>
        options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(LocaleCatalog)));

// Model binding's own messages ("The value 'x' is not valid"), in the display language.
builder.Services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
{
    var messages = options.ModelBindingMessageProvider;
    messages.SetMissingBindRequiredValueAccessor(name => Loc.T("validation.missingBindRequiredValue", new { name }));
    messages.SetMissingKeyOrValueAccessor(() => Loc.T("validation.missingKeyOrValue"));
    messages.SetMissingRequestBodyRequiredValueAccessor(() => Loc.T("validation.missingRequestBody"));
    messages.SetValueMustNotBeNullAccessor(value => Loc.T("validation.valueIsInvalid", new { value }));
    messages.SetAttemptedValueIsInvalidAccessor((value, name) => Loc.T("validation.attemptedValueIsInvalid", new { value, name }));
    messages.SetNonPropertyAttemptedValueIsInvalidAccessor(value => Loc.T("validation.nonPropertyAttemptedValueIsInvalid", new { value }));
    messages.SetUnknownValueIsInvalidAccessor(name => Loc.T("validation.unknownValueIsInvalid", new { name }));
    messages.SetNonPropertyUnknownValueIsInvalidAccessor(() => Loc.T("validation.nonPropertyUnknownValueIsInvalid"));
    messages.SetValueIsInvalidAccessor(value => Loc.T("validation.valueIsInvalid", new { value }));
    messages.SetValueMustBeANumberAccessor(name => Loc.T("validation.valueMustBeANumber", new { name }));
    messages.SetNonPropertyValueMustBeANumberAccessor(() => Loc.T("validation.nonPropertyValueMustBeANumber"));
});

// ── UI languages ──────────────────────────────────────────────────────────────
// English is built in; other languages are JSON files dropped into a folder (see LocaleCatalog).
// Registered ahead of AddLocalization so its TryAdd leaves this factory in place of the .resx one.
builder.Services.AddSingleton(sp =>
{
    var catalog = new LocaleCatalog(sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<ILogger<LocaleCatalog>>());
    // Text built outside Razor (page models, API errors, Infrastructure) reads it through Loc.
    Loc.Use(catalog);
    return catalog;
});
builder.Services.AddSingleton<Microsoft.Extensions.Localization.IStringLocalizerFactory, JsonStringLocalizerFactory>();
builder.Services.AddSingleton<Microsoft.Extensions.Localization.IStringLocalizer>(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizerFactory>().Create(typeof(LocaleCatalog)));
builder.Services.AddLocalization();

// Blazor migration (Phase 0): Razor Pages and Razor Components coexist during the incremental
// per-page migration below — AddRazorPages/MapRazorPages above stays for every page not yet
// converted. Static SSR is the default render mode for every migrated page (matches Razor Pages'
// per-request DI scope exactly); AddInteractiveServerComponents only makes InteractiveServer
// available to opt into per-component, it doesn't apply it app-wide.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();

// ── LiveView.CustomPort: open a matching second Kestrel listener ────────────────
// PortSegmentationMiddleware only ever gatekept which port a request must arrive on — under IIS the
// actual second socket was a manually-added IIS site binding. Self-hosted Kestrel has no IIS to bind
// to, so this reads the same DB-backed setting synchronously here, before the DI container/
// ISettingsResolver exist, and opens the matching listener itself below. Best-effort: pre-setup there
// is no Settings table yet, and a transient DB hiccup here shouldn't crash startup — worst case the
// custom port just doesn't come up until the next successful restart. "Change requires a service
// restart" — same accepted model as ClientEndpointConfig/SegmentSeconds elsewhere in this codebase —
// see PortSegmentationMiddleware's and LiveViewModel.CustomPort's doc comments.
// WebServer.Http3Enabled is read here too, for the same reason: Kestrel's protocols are fixed at startup.
int? webMediaPort = null;
var http3Enabled = true;
var earlyConnectionString = DatabaseConfig.GetConnectionString(builder.Configuration);
if (!string.IsNullOrWhiteSpace(earlyConnectionString))
{
    try
    {
        // Short timeout: this runs before the service has connected to the SCM, and an unreachable
        // server would otherwise spend the default 15 s of its 30-second start budget here.
        var earlyOps = DatabaseConfig.GetOps(builder.Configuration);
        await using var earlyConn = earlyOps.CreateConnection(earlyConnectionString, connectTimeoutSeconds: 5);
        await earlyConn.OpenAsync();
        await using var earlyCmd = earlyConn.CreateCommand();
        // Key is a reserved word in both, quoted each server's way.
        earlyCmd.CommandText = earlyOps is MariaDbOps
            ? "SELECT `Key`, Value FROM Settings WHERE `Key` IN (@MediaPortKey, @Http3Key)"
            : "SELECT [Key], Value FROM Settings WHERE [Key] IN (@MediaPortKey, @Http3Key)";
        AddEarlyParameter(earlyCmd, "@MediaPortKey", PortSegmentationMiddleware.SettingKey);
        AddEarlyParameter(earlyCmd, "@Http3Key", WebServerProtocols.Http3SettingKey);
        await using var earlyReader = await earlyCmd.ExecuteReaderAsync();
        while (await earlyReader.ReadAsync())
        {
            var key = earlyReader.GetString(0);
            var raw = earlyReader.IsDBNull(1) ? null : earlyReader.GetString(1);
            if (key == PortSegmentationMiddleware.SettingKey)
            {
                if (int.TryParse(raw, out var parsedMediaPort) && parsedMediaPort is > 0 and <= 65535)
                    webMediaPort = parsedMediaPort;
            }
            else if (bool.TryParse(raw, out var parsedHttp3))
                http3Enabled = parsedHttp3;
        }
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        // The file log, not the console — a service's console output goes nowhere.
        webFileLogger.CreateLogger("Startup").LogWarning(ex, "Could not read startup settings: {Message}", ex.Message);
    }
}

// ── Kestrel / HTTPS certificate ──────────────────────────────────────────────
// Self-hosted Kestrel — mirrors LarisVMS.Node's own client-endpoint block (Program.cs there) using
// the exact same CertHolder/CertHolderOptions/CertWatcherService from LarisVMS.Relay, unchanged.
// Path/Password read from the standard ASP.NET Core Kestrel convention
// (Kestrel:Certificates:Default:Path/:Password) so the config shape is immediately recognizable, even
// though the actual load/hot-reload is this hand-rolled CertHolder, not Kestrel's own (non-hot-
// reloading) cert binding.
var pfxPath = builder.Configuration["Kestrel:Certificates:Default:Path"];
var pfxPassword = builder.Configuration["Kestrel:Certificates:Default:Password"];
// Blank the same keys for Kestrel itself: UseHttps() below makes KestrelConfigurationLoader load
// Kestrel:Certificates:Default eagerly, and a wrong password or bad path there throws out of Build()
// before CertHolder's self-signed fallback can help — the service just crash-loops.
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Kestrel:Certificates:Default:Path"] = "",
    ["Kestrel:Certificates:Default:Password"] = "",
});
var certLogger = webFileLogger.CreateLogger("Certificate");
var selfSignedPfxPath = Path.Combine(LarisVMS.Core.LarisPaths.DataRoot, "web.selfsigned.pfx");
// AllowInsecure: true — a fresh install has no real cert configured yet, and ConfigureKestrel below
// only opens a listener when a certificate actually loaded, so refusing the self-signed fallback would
// leave a brand-new install completely unreachable (no way to even get to the setup wizard). Matches
// Node's own default behavior; the admin swaps in a real cert and restarts whenever ready.
var certHolder = new CertHolder(
    new CertHolderOptions(pfxPath, pfxPassword, AllowInsecure: true, Environment.MachineName, selfSignedPfxPath,
        AutoRenewSelfSigned: false),
    certLogger);
certHolder.Load(); // logs the outcome (and LastError) to the file log itself
// And on the console, which is all `docker logs` and the systemd journal show.
if (certHolder.LastError is { } certLoadError)
    await Console.Error.WriteLineAsync(certHolder.IsSelfSigned ? $"{certLoadError} Using a self-signed certificate instead." : certLoadError);

var httpsPort = builder.Configuration.GetValue<int?>("Kestrel:HttpsPort") ?? 8444;
#pragma warning disable CA1416 // IsSupported is itself the platform check
var webServerProtocols = new WebServerProtocols(http3Enabled, System.Net.Quic.QuicListener.IsSupported);
#pragma warning restore CA1416
string http3State;
if (webServerProtocols.Http3Active) http3State = "enabled";
else if (!webServerProtocols.Http3Supported) http3State = "unavailable on this OS; using HTTP/2";
else http3State = "turned off in Settings; using HTTP/2";
webFileLogger.CreateLogger("Startup").LogInformation("HTTP/3 {State}", http3State);
builder.WebHost.ConfigureKestrel(o =>
{
    // IIS's own requestFiltering maxAllowedContentLength silently provided a ceiling on request size
    // before — that ceiling disappears once Kestrel hosts directly unless set explicitly here.
    // 10 MB by default; the few endpoints that take more (floor plan images, node reports) raise it
    // themselves with RequestSizeLimitAttribute, so an anonymous request can't stream gigabytes.
    o.Limits.MaxRequestBodySize = 10L * 1024 * 1024;
    o.AddServerHeader = false; // no "Server: Kestrel" banner
    // HTTP/2 lets every tab's requests share one connection; HTTP/1.1's six-per-host limit let a few
    // tabs' long-lived streams (notifications SSE) stall page loads. Browsers send WebSockets over
    // HTTP/2 as an extended CONNECT (RFC 8441), so every WebSocket route accepts CONNECT as well as
    // GET (WebSocketMethods below). HTTP/3 (QUIC, UDP on the same port) is added when the OS supports
    // it and Settings → Security leaves it on; Kestrel advertises it via Alt-Svc. WebSockets never use
    // HTTP/3 — Kestrel doesn't implement RFC 9220, so browsers keep them on HTTP/2 or HTTP/1.1.
    var protocols = webServerProtocols.Http3Active
        ? Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2AndHttp3
        : Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2;
    if (certHolder.Current is not null)
        o.ListenAnyIP(httpsPort, lo => lo.UseHttps(h =>
        {
            h.ServerCertificateSelector = (_, _) => certHolder.Current;
        }).Protocols = protocols);
    if (webMediaPort is { } mediaPort && certHolder.Current is not null)
        o.ListenAnyIP(mediaPort, lo => lo.UseHttps(h =>
        {
            h.ServerCertificateSelector = (_, _) => certHolder.Current;
        }).Protocols = protocols);
});
builder.Services.AddSingleton(certHolder);
builder.Services.AddSingleton(webServerProtocols);
if (certHolder.Current is not null)
    builder.Services.AddSingleton<IHostedService>(sp => new CertWatcherService(
        certHolder, sp.GetRequiredService<ILoggerFactory>().CreateLogger<CertWatcherService>()));
// UseHttpsRedirection below would otherwise have to infer the port from IServerAddressesFeature —
// explicit is safer now that it's not the standard 443.
builder.Services.Configure<Microsoft.AspNetCore.HttpsPolicy.HttpsRedirectionOptions>(o => o.HttpsPort = httpsPort);

// Behind a reverse proxy: ReverseProxy:KnownProxies in appsettings lists its addresses. Only those are
// believed about the client's address and scheme (X-Forwarded-For / -Proto), so allow lists, audit
// entries, and HTTPS checks see the real client. Empty, the default, ignores the headers entirely.
var knownProxies = builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [];
var forwardedProxies = knownProxies
    .Select(p => System.Net.IPAddress.TryParse(p, out var ip) ? ip : null)
    .OfType<System.Net.IPAddress>().ToList();
if (forwardedProxies.Count > 0)
{
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var ip in forwardedProxies) options.KnownProxies.Add(ip);
        options.ForwardLimit = 1;
    });
}

var app = builder.Build();
// Created now rather than on first use, so background services' text (Loc) is in the right language from the start.
app.Services.GetRequiredService<LocaleCatalog>();

// Wire the Data Protection provider into the DB-column encryption helper before any DB access.
SecretProtection.Configure(app.Services.GetRequiredService<IDataProtectionProvider>());
LarisVMS.Web.Helpers.UserFacingError.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Pages");
// The audit chain's anchor (key fingerprint and start), kept outside the database: see AuditChainAnchorFile.
LarisVMS.Infrastructure.Services.AuditChainStore.Anchors =
    new LarisVMS.Infrastructure.Security.AuditChainAnchorFile(LarisVMS.Infrastructure.Security.AuditChainAnchorFile.DefaultPath);

// Migrations, bundled builds and the role/camera-group seeds run in StartupDatabaseTasks (the first
// hosted service), not here: work before app.Run() counts against the SCM's 30-second start timeout.

if (forwardedProxies.Count > 0) app.UseForwardedHeaders();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
// Headers first, so static files (scripts, the service worker) get nosniff, frame and CSP headers too.
app.UseSecurityHeaders();
app.UseStaticFiles();
app.UseSetupRedirect();
app.UseRegistrationDisabled();
// After the setup gate, not before: pre-setup there may be no Settings table to read yet, and every
// request pre-setup is already confined to the wizard's own exempt paths anyway.
app.UsePortSegmentation();
// M20 pass 2: same "after the setup gate" reasoning — pre-setup there's no admin yet to have
// configured a list, so it would read empty/open regardless.
app.UseIpAllowList();

app.UseRouting();
// API responses (key backups, audit exports, export manifests, video downloads, JSON) aren't kept in
// the browser's cache, where they'd outlast signing out on a shared computer. Responses that set
// their own caching (thumbnails, scene images) keep it.
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path;
    if (path.StartsWithSegments("/api") || path.StartsWithSegments("/export-download") || path.StartsWithSegments("/playback-segment"))
        ctx.Response.OnStarting(() =>
        {
            if (!ctx.Response.Headers.ContainsKey(Microsoft.Net.Http.Headers.HeaderNames.CacheControl))
                ctx.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    await next(ctx);
});
// Needed before UseAuthorization so the /live WS upgrade request survives the pipeline as a
// WebSocket rather than being treated as a normal HTTP request that happens to ask for an upgrade.
// A connection whose other end stopped answering is closed instead of waiting for TCP to notice. Longer
// than a live viewer may lag (LiveViewerHandler), so a slow one isn't cut off by this.
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30), KeepAliveTimeout = TimeSpan.FromSeconds(90) });
app.UseAuthentication();
// Cross-site WebSockets and API calls riding the sign-in cookie are refused (OriginCheckMiddleware).
app.UseMiddleware<OriginCheckMiddleware>();
// Runs after cookie auth but before authorization, mirroring dploid's AgentAuthMiddleware
// placement — it establishes the node principal (via HttpContext.Items, not a ClaimsPrincipal,
// since these endpoints don't carry [Authorize] policies) independently of the cookie scheme.
app.UseMiddleware<NodeAuthMiddleware>();
// Failover plan phase 2: same shape as NodeAuthMiddleware, for /api/proxies/*.
app.UseMiddleware<ProxyAuthMiddleware>();
// M20 pass 1: authenticates /api/v1/* via the "X-Api-Key" header — see its own doc comment for why
// this one *does* build a real ClaimsPrincipal (role claim only, no NameIdentifier) rather than using
// HttpContext.Items the way NodeAuthMiddleware does.
app.UseMiddleware<ApiKeyAuthMiddleware>();
// A password an admin set must be replaced by the person's own, and two-factor sign-in set up when
// it's required, before they use anything else.
app.UseMiddleware<AccountSetupRequiredMiddleware>();
// Admin pages ask for the password again unless it was given in the last 15 minutes.
app.UseMiddleware<StepUpMiddleware>();
// After every sign-in scheme above, so a signed-in user's own language choice is known.
app.UseMiddleware<LocaleMiddleware>();
app.UseAuthorization();
app.UseRateLimiter();
// Must come after UseRouting/UseAuthorization, before endpoint mapping — required by Blazor's
// enhanced forms (AntiforgeryToken) and by ordinary Razor Pages POST handlers alike.
app.UseAntiforgery();

app.MapRazorPages();
app.MapLocaleEndpoints();
// The node pages were merged into /Admin/Nodes; keep old bookmarks and links working.
app.MapGet("/Admin/NodeBuilds", () => Results.Redirect("/Admin/Nodes#builds"));
app.MapGet("/Admin/Settings/Nodes", () => Results.Redirect("/Admin/Nodes#settings"));
app.MapRazorComponents<LarisVMS.Web.Components.App>()
    .AddInteractiveServerRenderMode();
app.MapHealthChecks("/health").AllowAnonymous();

// Web app manifest — what lets a phone's browser install the site as an app. Anonymous because
// browsers fetch it without credentials. Name follows Branding; icons are the shipped defaults
// (wwwroot/icons, regenerated by tools/generate-pwa-icons.py).
app.MapGet("/manifest.webmanifest", async (IBrandingService brandingService) =>
{
    var appName = BrandingOptions.DefaultAppName;
    try { appName = (await brandingService.GetAsync()).AppName; }
    catch { /* pre-setup: no schema yet */ }

    var manifest = new
    {
        id = "/",
        name = appName,
        short_name = appName.Length > 12 ? appName[..12].TrimEnd() : appName,
        start_url = "/",
        scope = "/",
        display = "standalone",
        background_color = "#f3f2f2",
        theme_color = "#f3f2f2",
        icons = new[]
        {
            new { src = "/icons/icon-192.png", sizes = "192x192", type = "image/png", purpose = "any" },
            new { src = "/icons/icon-512.png", sizes = "512x512", type = "image/png", purpose = "any" },
            new { src = "/icons/icon-maskable-512.png", sizes = "512x512", type = "image/png", purpose = "maskable" }
        }
    };
    return Results.Json(manifest, contentType: "application/manifest+json");
}).AllowAnonymous();

// ── Node control plane ──────────────────────────────────────────────────────
// /register is anonymous (it authenticates with the one-time registration key in the body instead) —
// every other route is authenticated by NodeAuthMiddleware above and reads the Node it attached to
// ── Admin node vision-models fetch (Phase 2 Blazor migration) ────────────────
// Ported from NodesModel.OnGetLocalModelsAsync (Pages/Admin/Nodes.cshtml.cs) when that page moved to
// Components/Pages/Admin/Nodes.razor — Razor Pages' second-GET-handler convention (?handler=
// LocalModels) has no Blazor equivalent. A separate group from nodesApi just below on purpose: this
// one is reached by an admin's own browser/cookie session (Nodes.Edit), nodesApi is reached by a
// recorder node itself via its own bearer token (NodeAuthMiddleware) — different principal types
// entirely, so this must never be mounted under /api/nodes/*.
var adminNodesApi = app.MapGroup("/api/admin/nodes").RequireAuthorization("Nodes.Edit");

adminNodesApi.MapGet("/{id:guid}/vision-models", async (Guid id, INodeService nodeService,
    LarisVMS.Web.Services.NodeControlClient nodeControlClient, CancellationToken ct) =>
{
    var node = (await nodeService.ListAsync(ct)).FirstOrDefault(n => n.Id == id);
    if (node is null) return Results.Json(Array.Empty<object>());

    var models = await nodeControlClient.GetVisionModelsAsync(node, ct);
    return Results.Json(models);
});

// HttpContext.Items rather than from a ClaimsPrincipal.
var nodesApi = app.MapGroup("/api/nodes")
    // Nodes aren't signed-in users: NodeAuthMiddleware checks their bearer secret instead.
    .AllowAnonymous()
    // Segment, motion, and event report batches can be several MB after a node was offline.
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64L * 1024 * 1024));

nodesApi.MapPost("/register", async (HttpContext ctx, NodeRegisterRequest request, INodeService nodeService, ISigningKeyService signing,
    INotificationService notifications, CancellationToken ct) =>
{
    try
    {
        var registered = await nodeService.RegisterAsync(request, ct);
        var nodeIp = ctx.Connection.RemoteIpAddress?.ToString();
        await notifications.NotifySuperAdminsAsync(() => Loc.T("api.nodeWaitingForApproval"),
            () => Loc.T("api.nodeWaitingForApprovalBody", new { host = request.Hostname, ip = nodeIp }), "/Admin/Nodes", ct);
        return Results.Json(registered with { UpdateSigningKeyPem = await signing.GetActivePublicKeyPemAsync(ct) });
    }
    catch (UnauthorizedAccessException)
    {
        return Results.Unauthorized();
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(ex.Message);
    }
}).RequireRateLimiting("register").WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024));

nodesApi.MapPost("/heartbeat", async (HttpContext ctx, NodeHeartbeatRequest request, INodeService nodeService,
    INodeBuildService nodeBuildService, ISettingsResolver settings, IAuditService auditService, ISigningKeyService signing,
    INotificationService notifications, IExportService exportService, CancellationToken ct) =>
{
    // LastSeenAt/Status/LastIpAddress are already updated by NodeAuthMiddleware's AuthenticateAsync
    // call for every authenticated request. Version/LivePort can only be updated here, not in the
    // middleware — middleware runs before this handler's request body is bound, so it has nothing
    // reported to stamp; this is the one place NodeHeartbeatRequest's fields are actually read.
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;

    // ── Failover plan phase 5: rolling-nonce replay check + secret rotation ───────────────────────
    // Runs before any state write below. A replayed heartbeat (a stale echoed nonce) is rejected
    // outright and gets nothing — not a storage-stats update, not an update offer, not a new nonce.
    var security = await nodeService.ApplyCheckInSecurityAsync(node.Id, request.Nonce,
        IpAllowListPolicy.ToUrlHost(ctx.Connection.RemoteIpAddress), ct);
    if (security.ReplayRejected)
    {
        await auditService.LogAsync("Node.AuthReplay", null, node.Name, ctx.Connection.RemoteIpAddress?.ToString(),
            $"{node.Name} ({node.Id}) sent a stale or missing check-in nonce — heartbeat rejected as a possible replay.", ct);
        return Results.Unauthorized();
    }
    if (security.IpChangedFrom is { } previousIp)
        await auditService.LogAsync("Node.AddressChanged", null, node.Name, ctx.Connection.RemoteIpAddress?.ToString(),
            $"{node.Name} ({node.Id}) now checks in from {ctx.Connection.RemoteIpAddress} (was {(previousIp.Length == 0 ? "unknown" : previousIp)}).", ct);

    await nodeService.RecordHeartbeatAsync(node.Id, request.FreeBytes, request.TotalBytes, request.Version, request.LivePort,
        request.SentAtUtc, DateTime.UtcNow, request.DetectedEncoders, request.DetectedAccelerators,
        request.ArchiveFreeBytes, request.ArchiveTotalBytes, request.StoragePressureActive,
        request.ClientEndpointReportedPort, request.ClientEndpointCertNotAfterUtc,
        request.ClientEndpointCertIsSelfSigned, request.ClientEndpointLastError, request.PartnerHealthReports,
        request.HostStats, request.StorageBlockedByEvidenceLocks, request.ClientEndpointCertSha256, ct);
    await nodeService.RecordInContainerAsync(node.Id, request.InContainer, ct);
    // Exports run inside the node's process, so a restart ends them without a word.
    if (request.UptimeSeconds is { } uptime and >= 0)
        await exportService.FailItemsLostToRestartAsync(node.Id, DateTime.UtcNow.AddSeconds(-uptime), ct);
    if (await nodeService.FillClientEndpointHostAsync(node.Id, request.ClientEndpointHost, ct))
        await auditService.LogAsync("Node.ClientEndpointHostReported", null, node.Name, ctx.Connection.RemoteIpAddress?.ToString(),
            $"{node.Name} ({node.Id}) had no client endpoint host; now using the one set on the node: {request.ClientEndpointHost!.Trim()}.", ct);
    // Camera certificates the node refused under pinning: audit log and Super Admins.
    foreach (var refusal in (request.CameraCertificateRefusals ?? []).Take(50))
        if (!string.IsNullOrWhiteSpace(refusal.Host) && refusal.Host.Length <= 255 && refusal.Presented is { Length: 64 } presented
            && presented.All(char.IsAsciiHexDigit))
            LarisVMS.Web.Services.CameraCertificatePinService.ReportRefusal(
                new string(refusal.Host.Where(c => !char.IsControl(c)).ToArray()), presented, node.Name);
    // AI detection on a slower backend than the one asked for (say DirectML instead of CUDA, because
    // cuDNN went missing) is otherwise only a line in the node's log — tell someone who can fix it.
    if (await nodeService.RecordVisionBackendAsync(node.Id, request.VisionBackend, ct) && request.VisionBackend is { } degraded)
        await notifications.NotifySuperAdminsAsync(() => Loc.T("api.aiDetectionRunningSlow"),
            () => Loc.T("api.aiDetectionRunningSlowBody", new { node = node.Name, provider = degraded.Provider, requested = degraded.Requested, notes = string.Join(" ", degraded.Notes) }).TrimEnd(),
            "/Admin/Nodes", ct);

    // ── Auto-update check ────────────────────────────────────────────────
    // Global-only gate (the Nodes page's NodeAutoUpdate.Enabled) — no per-node override for this
    // first pass, unlike Retention/Recording.Mode which do walk Camera -> Node -> Global.
    NodeUpdateInfoDto? updateAvailable = null;
    var autoUpdateEnabled = await settings.GetAsync("NodeAutoUpdate.Enabled", true, ct: ct);
    // A node in a Docker container is updated by pulling a new image, never by a pushed build.
    var nodeInContainer = request.InContainer ?? node.InContainer;
    if (autoUpdateEnabled && !nodeInContainer && node.Status is not (NodeStatus.Pending or NodeStatus.Disabled))
    {
        // node.Platform is set once at registration (NodeRegisterRequest.Platform) and never
        // updated by a heartbeat — same as dploid's agent.OSPlatform. Each platform has its own
        // approved build, so Windows and Linux nodes on one server each get theirs. A node registered
        // before platforms were reported is a Windows one (PlatformId.Legacy).
        var platform = node.Platform ?? LarisVMS.Core.PlatformId.Legacy;
        var latestBuild = await nodeBuildService.GetLatestForPlatformAsync(platform, ct);
        if (latestBuild is not null && NodeVersionComparer.IsNewer(latestBuild.Version, request.Version))
        {
            var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            // Vision* stays null (never offered) unless this build actually has a registered Vision
            // Service binary — see NodeBuildVersion.VisionFilePath's own doc comment for why a build
            // can legitimately have none (a package built with -SkipNodeVision, or an older build
            // that predates this column).
            var visionSha256 = latestBuild.VisionFilePath is not null ? latestBuild.VisionSha256 : null;
            var signature = await signing.SignAsync(
                UpdateSignature.UpdatePayload(platform, latestBuild.Version, latestBuild.Sha256, visionSha256), ct);
            // The native backend libraries ride along with the Vision Service binary (BackendsBundle):
            // the node fetches them only when their stamp differs from what it has.
            var backends = visionSha256 is not null && latestBuild is { BackendsFilePath: not null, BackendsStamp: { } backendsStamp }
                ? await signing.SignAsync(UpdateSignature.BackendsPayload(platform, latestBuild.Version, backendsStamp), ct)
                : null;
            updateAvailable = new NodeUpdateInfoDto(
                latestBuild.Version, $"{baseUrl}/api/nodes/download/{latestBuild.Id}",
                latestBuild.Sha256, latestBuild.SizeBytes,
                latestBuild.VisionFilePath is not null ? $"{baseUrl}/api/nodes/download/{latestBuild.Id}/vision" : null,
                visionSha256, latestBuild.VisionSizeBytes,
                signature.Signature, signature.PublicKeyPem, latestBuild.PublisherSignature,
                backends is null ? null : $"{baseUrl}/api/nodes/download/{latestBuild.Id}/backends",
                backends is null ? null : latestBuild.BackendsSha256,
                backends is null ? null : latestBuild.BackendsSizeBytes,
                backends is null ? null : latestBuild.BackendsStamp,
                backends?.Signature,
                backends is null ? null : latestBuild.BackendsPublisherSignature);
        }
    }

    return Results.Json(new NodeHeartbeatResponse(IntervalSeconds: 30, updateAvailable,
        security.NextNonce, security.NewSecret,
        await settings.GetAsync(LarisVMS.Web.Services.ServerCertificateSettings.CheckKey, nameof(ServerCertificateCheck.TrustOnFirstUse), ct: ct)));
});

// Recorder-node auto-update download — same nodesApi group as everything else here, so it's
// Bearer-authenticated by NodeAuthMiddleware exactly like the rest of /api/nodes/*. Any authenticated
// node can download any build (not scoped to the requesting node's own platform the way dploid's
// agent-download endpoint is) since the buildId a node was ever handed already came from the
// heartbeat handler's own platform-matched lookup above — there's nothing to re-validate here.
nodesApi.MapGet("/download/{buildId:guid}", async (Guid buildId, INodeBuildService nodeBuildService, CancellationToken ct) =>
{
    var build = await nodeBuildService.GetDownloadInfoAsync(buildId, ct);
    if (build is null || !File.Exists(build.FilePath)) return Results.NotFound();
    return Results.File(build.FilePath, "application/octet-stream",
        LarisVMS.Core.ExecutableName.For(LarisVMS.Core.ExecutableName.Node, build.Platform));
});

// Companion to the download route above, for the optional Vision Service binary a build may carry
// alongside its Node exe — see NodeBuildVersion.VisionFilePath's own doc comment. 404 both when the
// build itself doesn't exist and when it exists but was never given a Vision binary, since a node only
// ever requests this URL when the heartbeat response's own VisionDownloadUrl was non-null in the first
// place — either case means there's genuinely nothing to serve.
nodesApi.MapGet("/download/{buildId:guid}/vision", async (Guid buildId, INodeBuildService nodeBuildService, CancellationToken ct) =>
{
    var build = await nodeBuildService.GetDownloadInfoAsync(buildId, ct);
    if (build?.VisionFilePath is not { } visionPath || !File.Exists(visionPath)) return Results.NotFound();
    return Results.File(visionPath, "application/octet-stream",
        LarisVMS.Core.ExecutableName.For(LarisVMS.Core.ExecutableName.VisionService, build.Platform));
});

// The build's native backend libraries (onnxruntime-backends.zip), offered beside the Vision
// Service binary. 404 when the build has none.
nodesApi.MapGet("/download/{buildId:guid}/backends", async (Guid buildId, INodeBuildService nodeBuildService, CancellationToken ct) =>
{
    var build = await nodeBuildService.GetDownloadInfoAsync(buildId, ct);
    if (build?.BackendsFilePath is not { } backendsPath || !File.Exists(backendsPath)) return Results.NotFound();
    return Results.File(backendsPath, "application/zip", LarisVMS.Core.Update.BackendsBundle.ZipFileName);
});

nodesApi.MapGet("/config", async (HttpContext ctx, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    return Results.Json(await nodeService.GetConfigAsync(node.Id, ct));
});

// Faces: the named people every node matches live faces against (their reference embeddings, no
// pictures). A node fetches it when NodeConfigResponse.FaceGalleryVersion changes.
nodesApi.MapGet("/face-gallery", async (IFaceService faces, CancellationToken ct) =>
    Results.Json(await faces.GetGalleryAsync(ct)));

// A detection model .onnx a node doesn't have bundled (YOLOX — D-FINE ships in the package). Served
// from the server's own detection-models cache, fetched once from the pinned upstream on a miss.
// Bearer-authenticated like the rest of /api/nodes/*; any authenticated node may fetch any model.
nodesApi.MapGet("/detection-model/{family}/{variant}", async (
    string family, string variant, LarisVMS.Web.Services.DetectionModelDistributor distributor, CancellationToken ct) =>
{
    if (!LarisVMS.Web.Services.DetectionModelDistributor.IsKnown(family, variant)) return Results.NotFound();
    try
    {
        var stream = await distributor.OpenAsync(family, variant, ct);
        return stream is null ? Results.NotFound() : Results.Stream(stream, "application/octet-stream");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(
            Loc.T("api.modelUnavailable", new { model = $"{family}/{variant}", message = ex.Message }),
            statusCode: StatusCodes.Status502BadGateway);
    }
});

// A large Vision Service native dependency the node package doesn't bundle — currently just
// onnxruntime_providers_cuda.dll (~320 MB), which only NVIDIA nodes load. Seeded into the server's
// cache from the Web package (BundledBuildRegistrar); a node with no seeded file runs without CUDA. Bearer-auth like the rest
// of /api/nodes/*.
// Each node gets the copy for its own platform (Windows .dll, Linux .so); a copy the server doesn't
// have yet is fetched in the background, and the node asks again later.
nodesApi.MapGet("/vision-native/{name}/info", async (string name, HttpContext ctx, LarisVMS.Web.Services.VisionNativeDistributor distributor,
    ISigningKeyService signing, CancellationToken ct) =>
{
    if (!LarisVMS.Web.Services.VisionNativeDistributor.IsKnown(name)) return Results.NotFound();
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    var info = distributor.GetInfo(name, node.Platform ?? LarisVMS.Core.PlatformId.Legacy);
    if (info is null) return Results.NotFound();
    var signature = await signing.SignAsync(UpdateSignature.NativePayload(info.Name, info.Sha256), ct);
    return Results.Json(info with { Signature = signature.Signature, SigningKeyPem = signature.PublicKeyPem });
});

nodesApi.MapGet("/vision-native/{name}", (string name, HttpContext ctx) =>
{
    if (!LarisVMS.Web.Services.VisionNativeDistributor.IsKnown(name)) return Results.NotFound();
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    var stream = LarisVMS.Web.Services.VisionNativeDistributor.Open(name, node.Platform ?? LarisVMS.Core.PlatformId.Legacy);
    return stream is null ? Results.NotFound() : Results.Stream(stream, "application/octet-stream");
});

nodesApi.MapPost("/segments", async (HttpContext ctx, List<SegmentReportItem> segments, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    await nodeService.RecordSegmentsAsync(node.Id, segments, ct);
    return Results.Ok();
});

// Feeds StorageManager's reconciliation sweep (hourly, not every 5-minute eviction cycle) — the
// node diffs this against what's actually on its own disk to find rows a past failed deletion
// report orphaned, and reports them through the same /segments/delete path above.
nodesApi.MapGet("/segments/paths", async (HttpContext ctx, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    return Results.Json(await nodeService.ListSegmentFilePathsAsync(node.Id, ct));
});

// Archive storage: feeds the node's archive-tier reconciliation — rows still marked primary storage
// whose file is actually on the archive volume (an admin repointed the storage root) get flipped.
// Server-directed retention: this node's segments overdue for deletion wherever the file lives (an
// old storage root, a camera that moved away). Paged by limit; the node keeps asking each sweep until
// the list comes back empty.
nodesApi.MapGet("/segments/expired", async (HttpContext ctx, INodeService nodeService, int? limit, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    return Results.Json(await nodeService.ListExpiredSegmentsAsync(node.Id, Math.Clamp(limit ?? 500, 1, 2000), ct));
});

nodesApi.MapGet("/segments/primary-paths", async (HttpContext ctx, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    return Results.Json(await nodeService.ListPrimaryTieredSegmentFilePathsAsync(node.Id, ct));
});

// Pass 2c: feeds StorageManager's own snapshot-reconciliation sweep, mirroring the shape of
// /segments/paths above — the node diffs this against its own cam-{id}/snapshots/ cache files to
// self-heal any crop image whose owning MotionSpan row has since been deleted independently (by
// MotionSpanRetentionService), not just as a side effect of that segment being evicted.
nodesApi.MapGet("/snapshots/span-ids", async (HttpContext ctx, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    return Results.Json(await nodeService.ListMotionSpanIdsAsync(node.Id, ct));
});

nodesApi.MapPost("/segments/delete", async (HttpContext ctx, SegmentDeleteRequest request, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    await nodeService.DeleteSegmentsAsync(node.Id, request.FilePaths, ct);
    return Results.Ok();
});

// Archive storage: the node moved these segment files from its primary volume to its archive volume
// (primary retention would have deleted them). Update the rows in place so playback finds them at
// the new path — the node serves either location transparently.
nodesApi.MapPost("/segments/relocate", async (HttpContext ctx, SegmentRelocateRequest request, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    await nodeService.RelocateSegmentsAsync(node.Id, request.Items, ct);
    return Results.Ok();
});

nodesApi.MapPost("/streams/info", async (HttpContext ctx, List<StreamInfoReportItem> items, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    await nodeService.UpdateStreamInfoAsync(node.Id, items, ct);
    return Results.Ok();
});

nodesApi.MapPost("/motion-spans", async (HttpContext ctx, List<MotionSpanReportItem> spans, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    await nodeService.RecordMotionSpansAsync(node.Id, spans, ct);
    return Results.Ok();
});

// Scene heatmap: grid-mode motion heat, the running totals for an hour from one node run.
nodesApi.MapPost("/motion-heat", async (HttpContext ctx, List<NodeMotionHeatReport> reports, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    await nodeService.RecordMotionHeatAsync(node.Id, reports, ct);
    return Results.Ok();
});

// M8 pass 6: raw ONVIF PullPoint notifications — separate from /motion-spans since a motion-
// classified event lands in both (this table for the full log, MotionSpans via its own report call
// for the timeline/gating pipeline), not one-or-the-other.
nodesApi.MapPost("/events", async (HttpContext ctx, List<CameraEventReportItem> events, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    await nodeService.RecordCameraEventsAsync(node.Id, events, ct);
    return Results.Ok();
});

// Footage encryption: a node fetches the data key to seal a camera's footage for a UTC day (created
// on first use), or a key by id to read an encrypted file. Only for cameras the node records, backs
// up, or holds footage of. 409 while encryption isn't set up (no master key or no backup yet).
nodesApi.MapPost("/footage-keys", async (HttpContext ctx, FootageKeyRequest request, IFootageKeyService keys, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    if (!await nodeService.NodeMayHoldCameraAsync(node.Id, request.CameraId, ct)) return Results.StatusCode(StatusCodes.Status403Forbidden);
    var key = await keys.GetOrCreateDataKeyAsync(request.CameraId, request.Day, ct);
    return key is { } k
        ? Results.Json(new FootageKeyResponse(k.KeyId, request.CameraId, Convert.ToBase64String(k.Key)))
        : Results.Conflict(Loc.T("api.footageEncryptionIsntSetUp"));
});

nodesApi.MapGet("/footage-keys/{id:guid}", async (HttpContext ctx, Guid id, IFootageKeyService keys, INodeService nodeService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    var key = await keys.GetDataKeyAsync(id, ct);
    if (key is not { } k) return Results.NotFound();
    if (!await nodeService.NodeMayHoldCameraAsync(node.Id, k.CameraId, ct)) return Results.StatusCode(StatusCodes.Status403Forbidden);
    return Results.Json(new FootageKeyResponse(id, k.CameraId, Convert.ToBase64String(k.Key)));
});

// One export item finishing (success or failure) — ExportRunner reports here once its ffmpeg
// concat exits. Scoped to the reporting node inside ApplyCompletionReportAsync itself, same as
// DeleteSegmentsAsync/UpdateStreamInfoAsync above.
nodesApi.MapPost("/exports/complete", async (HttpContext ctx, List<ExportCompleteReportItem> items, IExportService exportService, CancellationToken ct) =>
{
    var node = (Node)ctx.Items[NodeAuthMiddleware.HttpContextItemKey]!;
    await exportService.ApplyCompletionReportAsync(node.Id, items, ct);
    return Results.Ok();
});

// ── Failover plan phase 2: proxy control plane ──────────────────────────────────────────────────
// /register is anonymous (the one-time node registration key, reused); the rest is authenticated by
// ProxyAuthMiddleware, which stashes the MediaProxy on HttpContext.Items.
var proxiesApi = app.MapGroup("/api/proxies").AllowAnonymous(); // ProxyAuthMiddleware checks the proxy's secret

proxiesApi.MapPost("/register", async (HttpContext ctx, ProxyRegisterRequest request, IProxyService proxyService, ISigningKeyService signing,
    INotificationService notifications, CancellationToken ct) =>
{
    try
    {
        var registered = await proxyService.RegisterAsync(request, ct);
        var proxyIp = ctx.Connection.RemoteIpAddress?.ToString();
        await notifications.NotifySuperAdminsAsync(() => Loc.T("api.mediaProxyWaitingToBe"),
            () => Loc.T("api.mediaProxyWaitingToBeBody", new { host = request.Hostname, ip = proxyIp }), "/Admin/Proxies", ct);
        return Results.Json(registered with { UpdateSigningKeyPem = await signing.GetActivePublicKeyPemAsync(ct) });
    }
    catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
    catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
}).RequireRateLimiting("register").WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024));

proxiesApi.MapPost("/heartbeat", async (HttpContext ctx, ProxyHeartbeatRequest request, IProxyService proxyService,
    INodeBuildService nodeBuildService, ISettingsResolver settings, IAuditService auditService, ISigningKeyService signing, CancellationToken ct) =>
{
    var proxy = (MediaProxy)ctx.Items[ProxyAuthMiddleware.HttpContextItemKey]!;

    var security = await proxyService.ApplyCheckInSecurityAsync(proxy.Id, request.Nonce, ct);
    if (security.ReplayRejected)
    {
        await auditService.LogAsync("Proxy.AuthReplay", null, proxy.Name, ctx.Connection.RemoteIpAddress?.ToString(),
            $"{proxy.Name} ({proxy.Id}) sent a stale check-in nonce — heartbeat rejected as a possible replay.", ct);
        return Results.Unauthorized();
    }

    await proxyService.RecordHeartbeatAsync(proxy.Id, request.Version, request.SentAtUtc, DateTime.UtcNow,
        request.ReportedPort, request.CertNotAfterUtc, request.CertIsSelfSigned, request.LastError,
        request.NodeHealthReports, ct);
    await proxyService.RecordInContainerAsync(proxy.Id, request.InContainer, ct);

    // ── Auto-update check ────────────────────────────────────────────────
    // Same global-only gate (the Nodes page's NodeAutoUpdate.Enabled) and same approval queue as
    // recorder nodes — a proxy build is just a NodeBuildVersion whose Platform is "proxy-" plus the
    // proxy's OS ("proxy-win-x64", "proxy-linux-x64"), registered as Pending and only offered once
    // approved. A proxy registered before platforms were stored is a Windows one.
    ProxyUpdateInfoDto? updateAvailable = null;
    // A proxy in a Docker container is updated by pulling a new image, never by a pushed build.
    if (!(request.InContainer ?? proxy.InContainer) && await settings.GetAsync("NodeAutoUpdate.Enabled", true, ct: ct))
    {
        var proxyPlatform = LarisVMS.Core.PlatformId.ForProxy(proxy.Platform ?? LarisVMS.Core.PlatformId.Legacy);
        var latestBuild = await nodeBuildService.GetLatestForPlatformAsync(proxyPlatform, ct);
        if (latestBuild is not null && NodeVersionComparer.IsNewer(latestBuild.Version, request.Version))
        {
            var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            var signature = await signing.SignAsync(
                UpdateSignature.UpdatePayload(proxyPlatform, latestBuild.Version, latestBuild.Sha256, null), ct);
            updateAvailable = new ProxyUpdateInfoDto(latestBuild.Version,
                $"{baseUrl}/api/proxies/download/{latestBuild.Id}", latestBuild.Sha256, latestBuild.SizeBytes,
                signature.Signature, signature.PublicKeyPem, latestBuild.PublisherSignature);
        }
    }

    return Results.Json(new ProxyHeartbeatResponse(IntervalSeconds: 30, security.NextNonce, updateAvailable,
        await settings.GetAsync(LarisVMS.Web.Services.ServerCertificateSettings.CheckKey, nameof(ServerCertificateCheck.TrustOnFirstUse), ct: ct)));
});

// Proxy auto-update download — authenticated by ProxyAuthMiddleware exactly like the rest of
// /api/proxies/*. Any authenticated proxy can fetch any build; the buildId a proxy was handed already
// came from the heartbeat handler's own platform-matched lookup above, so there is nothing to
// re-validate here. Mirrors the recorder node's /api/nodes/download/{buildId}.
proxiesApi.MapGet("/download/{buildId:guid}", async (Guid buildId, INodeBuildService nodeBuildService, CancellationToken ct) =>
{
    var build = await nodeBuildService.GetDownloadInfoAsync(buildId, ct);
    if (build is null || !File.Exists(build.FilePath)) return Results.NotFound();
    return Results.File(build.FilePath, "application/octet-stream",
        LarisVMS.Core.ExecutableName.For(LarisVMS.Core.ExecutableName.Proxy, build.Platform));
});

proxiesApi.MapGet("/config", async (HttpContext ctx, IProxyService proxyService, CancellationToken ct) =>
{
    var proxy = (MediaProxy)ctx.Items[ProxyAuthMiddleware.HttpContextItemKey]!;
    return Results.Json(await proxyService.GetConfigAsync(proxy.Id, ct));
});

// Browsers open WebSockets with GET over HTTP/1.1 and CONNECT over HTTP/2 (RFC 8441).
string[] WebSocketMethods = ["GET", "CONNECT"];

// ── Live view media proxy (M5) ───────────────────────────────────────────────
// The browser only ever talks to this host, over the cert that already works — never directly to a
// node (see the plan's "Media path" section for why: nodes never need their own TLS certificate this
// way). Every byte is relayed here: browser <-> this proxy <-> node, over a second WebSocket this
// process opens outbound to the node's own Kestrel port on the LAN (plain HTTP — the short-lived
// signed token below is what keeps that port from being wide open to anything else on the LAN that
// knows the URL shape).
app.MapMethods("/live/{cameraId:guid}", WebSocketMethods, async (HttpContext ctx, Guid cameraId, ICameraService cameraService,
    ICameraAccessService cameraAccess, IAuditService auditService, LarisVMS.Web.Services.MediaRelayMetrics relayMetrics,
    LarisVMS.Web.Services.MediaRoutingService routing, UserConnectionRegistry connections, CancellationToken ct) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    // Global RBAC (Cameras.View, below) says this principal can view *some* camera's live feed —
    // CameraAccess narrows that to *this* camera. Previously unchecked here — the camera/view list
    // pages already filter by this same call, but this endpoint (the one that actually streams
    // video) took only the global gate, so a CameraAccess-restricted user could still open any other
    // camera's live feed directly by GUID. null means unrestricted (Super Admin or an All-scope grant).
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.View, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsync(Loc.T("api.youDontHaveAccessTo"), ctx.RequestAborted);
        return;
    }

    var camera = await cameraService.GetAsync(cameraId, ct);
    // Failover plan phase 3: live follows the camera to its backup node while its primary is down.
    var effNode = await routing.GetEffectiveRecordingNodeAsync(camera, ct);
    if (camera is null || effNode is not { LastIpAddress: { } ip, LivePort: { } port, MediaSigningKey: { } key })
    {
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await ctx.Response.WriteAsync(Loc.T("api.nodeNotLiveReadyDetail"), ctx.RequestAborted);
        return;
    }

    // Logged here — after the camera resolves, before the socket is accepted — rather than per page
    // load: this endpoint is opened once per camera actually watched, and (since the flat all-cameras
    // grid was removed in 0.80.0) it is the single chokepoint every live-viewing path in the app goes
    // through. A reconnect after a network blip does log a second entry; that's deliberate, an audit
    // trail should show each time the stream was actually opened rather than hide it behind session
    // bookkeeping.
    await auditService.LogAsync("Camera.View",
        ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), camera.Name, ct);

    var token = MediaToken.Issue(cameraId, key, TimeSpan.FromSeconds(60));
    // M18: forwarded as-is, not validated against anything here — see NodeConfigResponse.
    // AdaptiveStreamingEnabled's doc comment for why this tier doesn't also gate on the toggle; the
    // node's own /live route already falls back to Main whenever Sub isn't actually available.
    var role = ctx.Request.Query["role"].ToString();
    var roleQuery = string.Equals(role, "sub", StringComparison.OrdinalIgnoreCase) ? "&role=sub" : "";
    var nodeUri = NodeTlsTargets.Shared.Rewrite(new Uri($"ws://{ip}:{port}/live/{cameraId}?token={Uri.EscapeDataString(token)}{roleQuery}"));

    using var nodeSocket = new ClientWebSocket();
    nodeSocket.Options.RemoteCertificateValidationCallback = NodeTlsTargets.Shared.Check;
    // Also sent as ?token= above for a node that hasn't updated yet — see MediaTokenRequest's own
    // doc comment. The WebSocket upgrade request is still a plain HTTP GET at the point the node
    // reads this, so the header arrives the same way it would on any other request.
    nodeSocket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
    // Tells the node this session is relayed (and ended) by this server, so its cap on
    // browser-held tickets doesn't apply. A node without this check ignores the header.
    nodeSocket.Options.SetRequestHeader(MediaToken.RelayHeader,
        MediaToken.IssueFor(MediaToken.Purposes.Relay, cameraId, key, TimeSpan.FromSeconds(60)));
    try
    {
        await nodeSocket.ConnectAsync(nodeUri, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
        await ctx.Response.WriteAsync(NodeUnreachable(ctx, ex), ctx.RequestAborted);
        return;
    }

    using var socketSlot = LarisVMS.Web.Services.SocketLimiter.TryEnter(ctx);
    if (socketSlot is null)
    {
        ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests; // too many open live sockets for this person
        return;
    }
    using var browserSocket = await ctx.WebSockets.AcceptWebSocketAsync();
    // Failover plan phase 1: gauge how many live streams are still being relayed through this tier —
    // with the direct-streaming toggle on, this trends to zero (browsers connect straight to the node
    // and never reach here).
    relayMetrics.EnterLiveRelay();
    try
    {
        // Registered so disabling this user closes the relay at once, not when the viewer leaves.
        using var lease = connections.Register(ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, ct);
        // And re-checked every minute, so a change to camera access or roles ends it too.
        using var stillAllowed = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
        _ = RecheckLiveAccessAsync(ctx, cameraId, CameraAccessActions.View, stillAllowed);
        await ProxyLiveViewAsync(nodeSocket, browserSocket, stillAllowed.Token);
    }
    finally
    {
        relayMetrics.ExitLiveRelay();
    }
}).RequireAuthorization("Cameras.View");

// ── Two-way audio ────────────────────────────────────────────────────────────
// Push-to-talk from a live tile to the camera's speaker (talk.js <-> here <-> node TalkSessionHandler
// <-> camera's ONVIF audio backchannel). Always relayed through this host, even when video streams
// directly from the node: it's a few KB/s, and keeping it here puts the permission check, the
// one-talker-per-camera lock and the audit trail in one place. Gated like PTZ: Cameras.View globally,
// narrowed per camera by CameraAccessActions.Talk.
app.MapMethods("/talk/{cameraId:guid}", WebSocketMethods, async (HttpContext ctx, Guid cameraId, ICameraService cameraService,
    ICameraAccessService cameraAccess, IAuditService auditService, ITalkRecordingService recordings,
    LarisVMS.Web.Services.MediaRoutingService routing, LarisVMS.Web.Services.TalkSessionRegistry talkers,
    UserConnectionRegistry connections, ILoggerFactory loggerFactory, CancellationToken ct) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Talk, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsync(Loc.T("api.youDontHavePermissionTo"), ctx.RequestAborted);
        return;
    }

    var camera = await cameraService.GetAsync(cameraId, ct);
    if (camera is null)
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    var effNode = await routing.GetEffectiveRecordingNodeAsync(camera, ct);
    if (effNode is not { LastIpAddress: { } ip, LivePort: { } port, MediaSigningKey: { } key })
    {
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await ctx.Response.WriteAsync(Loc.T("api.thisCameraNodeIsntReachable"), ctx.RequestAborted);
        return;
    }

    var userId = ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
    var userName = ctx.User.Identity?.Name ?? "someone";
    using var socketSlot = LarisVMS.Web.Services.SocketLimiter.TryEnter(ctx);
    if (socketSlot is null)
    {
        ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests; // too many open live sockets for this person
        return;
    }
    using var browserSocket = await ctx.WebSockets.AcceptWebSocketAsync();

    // Accepted first, refused over the socket: a WebSocket handshake can't carry a readable error
    // body, and talk.js shows the message to the operator.
    async Task RefuseAsync(string message)
    {
        await browserSocket.SendAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { type = "error", message }),
            WebSocketMessageType.Text, true, ct);
        await browserSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    // A fresh string instance per connection: the registry tells holders apart by reference.
    var who = new string(userName.AsSpan());
    if (!talkers.TryAcquire(cameraId, who, out var holder))
    {
        await RefuseAsync($"{holder} is already talking through this camera.");
        return;
    }
    try
    {
        var token = MediaToken.IssueFor(MediaToken.Purposes.Talk, cameraId, key, TimeSpan.FromSeconds(60));
        using var nodeSocket = new ClientWebSocket();
        nodeSocket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        try
        {
            nodeSocket.Options.RemoteCertificateValidationCallback = NodeTlsTargets.Shared.Check;
            await nodeSocket.ConnectAsync(NodeTlsTargets.Shared.Rewrite(new Uri($"ws://{ip}:{port}/talk/{cameraId}?token={Uri.EscapeDataString(token)}")), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RefuseAsync("Couldn't reach this camera's recorder node.");
            return;
        }

        await auditService.LogAsync("Camera.Talk", userId, userName, ctx.Connection.RemoteIpAddress?.ToString(), camera.Name, ct);
        using var lease = connections.Register(userId, ct);
        using var stillAllowed = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
        _ = RecheckLiveAccessAsync(ctx, cameraId, CameraAccessActions.Talk, stillAllowed);
        await LarisVMS.Web.Services.TalkRelay.RunAsync(browserSocket, nodeSocket,
            new LarisVMS.Web.Services.TalkRelay.Context(cameraId, effNode.Id, userId, userName, recordings,
                loggerFactory.CreateLogger("Talk")),
            stillAllowed.Token);
    }
    finally
    {
        talkers.Release(cameraId, who);
    }
}).RequireAuthorization("Cameras.View");

// Object detection plan decision 6: live-view box overlay — a separate WS proxy from the video
// stream above, same token family (viewing a camera's boxes is the same authorization boundary as
// viewing its video). Unlike ProxyLiveViewAsync's pure byte relay, this one parses each JSON tick
// and attaches each box's category color before forwarding — Node and Vision Service both have no
// database access at all, so this proxy is the only tier that can.
app.MapMethods("/live/{cameraId:guid}/detections", WebSocketMethods, async (HttpContext ctx, Guid cameraId, ICameraService cameraService,
    ICameraAccessService cameraAccess, DetectedObjectCategoryColorCache colorCache, ISettingsResolver settings,
    LarisVMS.Web.Services.MediaRoutingService routing, UserConnectionRegistry connections,
    Microsoft.AspNetCore.Authorization.IAuthorizationService authorization, CancellationToken ct) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.View, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsync(Loc.T("api.youDontHaveAccessTo"), ctx.RequestAborted);
        return;
    }

    var camera = await cameraService.GetAsync(cameraId, ct);
    var effNode = await routing.GetEffectiveRecordingNodeAsync(camera, ct);
    if (camera is null || effNode is not { LastIpAddress: { } ip, LivePort: { } port, MediaSigningKey: { } key })
    {
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await ctx.Response.WriteAsync(Loc.T("api.thisCameraNodeHasntReported2"), ctx.RequestAborted);
        return;
    }

    var token = MediaToken.Issue(cameraId, key, TimeSpan.FromSeconds(60));
    var nodeUri = NodeTlsTargets.Shared.Rewrite(new Uri($"ws://{ip}:{port}/live/{cameraId}/detections?token={Uri.EscapeDataString(token)}"));

    using var nodeSocket = new ClientWebSocket();
    nodeSocket.Options.RemoteCertificateValidationCallback = NodeTlsTargets.Shared.Check;
    nodeSocket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
    try
    {
        await nodeSocket.ConnectAsync(nodeUri, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
        await ctx.Response.WriteAsync(NodeUnreachable(ctx, ex), ctx.RequestAborted);
        return;
    }

    // Read once per connection: speeds go to the browser already formatted in the configured unit.
    var speedUnit = await settings.GetAsync(SpeedUnits.SettingKey, SpeedUnits.Default, ct: ct);
    // Names of recognized people (and face boxes) only reach a viewer with Faces.View; for anyone
    // else they're removed here, not just hidden by the page.
    var showFaces = (await authorization.AuthorizeAsync(ctx.User, "Faces.View")).Succeeded;

    using var socketSlot = LarisVMS.Web.Services.SocketLimiter.TryEnter(ctx);
    if (socketSlot is null)
    {
        ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests; // too many open live sockets for this person
        return;
    }
    using var browserSocket = await ctx.WebSockets.AcceptWebSocketAsync();
    using var lease = connections.Register(ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, ct);
    using var stillAllowed = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
    _ = RecheckLiveAccessAsync(ctx, cameraId, CameraAccessActions.View, stillAllowed);
    await ProxyDetectionOverlayAsync(nodeSocket, browserSocket, colorCache, speedUnit, stillAllowed.Token, showFaces);
}).RequireAuthorization("Cameras.View");

// Object detection plan pass 3c-1: live per-zone motion score wash — same two-hop shape as the
// detections overlay above, but Cameras.Edit/Configure rather than .View, matching this same page's
// own /api/cameras/{id}/snapshot endpoint below: this data only has a purpose within zone editing.
// Unlike that overlay, Node already has everything the browser needs (a raw score plus the zone id
// the editor already has loaded from /api/cameras/{id}/zones) — no per-tick DB augmentation, so this
// is a pure relay rather than a parse-and-reattach proxy.
app.MapMethods("/live/{cameraId:guid}/motion-zones", WebSocketMethods, async (HttpContext ctx, Guid cameraId, ICameraService cameraService,
    ICameraAccessService cameraAccess, LarisVMS.Web.Services.MediaRoutingService routing, UserConnectionRegistry connections,
    CancellationToken ct) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Configure, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsync(Loc.T("api.youDontHaveConfigurationAccess"), ctx.RequestAborted);
        return;
    }

    var camera = await cameraService.GetAsync(cameraId, ct);
    var effNode = await routing.GetEffectiveRecordingNodeAsync(camera, ct);
    if (camera is null || effNode is not { LastIpAddress: { } ip, LivePort: { } port, MediaSigningKey: { } key })
    {
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await ctx.Response.WriteAsync(Loc.T("api.thisCameraNodeHasntReported2"), ctx.RequestAborted);
        return;
    }

    var token = MediaToken.IssueFor(MediaToken.Purposes.MotionZones, cameraId, key, TimeSpan.FromSeconds(60));
    var nodeUri = NodeTlsTargets.Shared.Rewrite(new Uri($"ws://{ip}:{port}/live/{cameraId}/motion-zones?token={Uri.EscapeDataString(token)}"));

    using var nodeSocket = new ClientWebSocket();
    nodeSocket.Options.RemoteCertificateValidationCallback = NodeTlsTargets.Shared.Check;
    nodeSocket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
    try
    {
        await nodeSocket.ConnectAsync(nodeUri, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
        await ctx.Response.WriteAsync(NodeUnreachable(ctx, ex), ctx.RequestAborted);
        return;
    }

    using var socketSlot = LarisVMS.Web.Services.SocketLimiter.TryEnter(ctx);
    if (socketSlot is null)
    {
        ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests; // too many open live sockets for this person
        return;
    }
    using var browserSocket = await ctx.WebSockets.AcceptWebSocketAsync();
    using var lease = connections.Register(ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, ct);
    using var stillAllowed = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
    _ = RecheckLiveAccessAsync(ctx, cameraId, CameraAccessActions.Configure, stillAllowed);
    await ProxyMotionZoneScoresAsync(nodeSocket, browserSocket, stillAllowed.Token);
}).RequireAuthorization("Cameras.Edit");

// Routes offered on the public API answer on both their own path and /api/v1, the only place API keys
// are accepted. Help/16-api.md documents them, and a test fails if a /api/v1 route is missing from it.
var apiRoutes = new ApiRoutes(app.MapGroup("/api"), app.MapGroup("/api/v1"));

// M8/M5: one-shot still frame — the zone editor's background image, same proxy shape as /live
// above but a plain HTTP GET instead of a WebSocket (mirrors /playback-segment's shape more than
// /live's, but reuses /live's token family since this authorizes a viewer for the camera's media
// in general, not one specific file). Cameras.Edit, not .View — capturing a frame on demand opens
// a real (if short) RTSP session against the camera, which is a configuration-adjacent action
// (only the zone editor calls this in M8 pass 1), not a passive view.
apiRoutes.Get("/cameras/{cameraId:guid}/snapshot", async (HttpContext ctx, Guid cameraId, ICameraService cameraService,
    ICameraAccessService cameraAccess, IHttpClientFactory httpFactory, IAuditService auditService,
    LarisVMS.Web.Services.MediaRoutingService routing, CancellationToken ct) =>
{
    // Configure, not View/Playback — this is the zone editor's own configuration-adjacent capture
    // (see this endpoint's own Cameras.Edit gate below), the same category CameraAccessActions.Ptz
    // narrows Cameras.View by for the PTZ endpoints above. Previously relied on the global gate alone.
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Configure, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHaveConfigurationAccess"), statusCode: StatusCodes.Status403Forbidden);

    var camera = await cameraService.GetAsync(cameraId, ct);
    var effNode = await routing.GetEffectiveRecordingNodeAsync(camera, ct);
    if (camera is null || effNode is not { LastIpAddress: { } ip, LivePort: { } port, MediaSigningKey: { } key })
    {
        return Results.Problem(
            Loc.T("api.thisCameraNodeHasntReported"),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    // The zone editor, signed in under /api, gets the whole picture, since it draws the privacy
    // areas. The public API's copy gets it masked, like recordings.
    var raw = !ctx.Request.Path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase);
    await auditService.LogAsync(raw ? "Camera.SnapshotUnmasked" : "Camera.Snapshot",
        ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, ctx.User.Identity?.Name,
        ctx.Connection.RemoteIpAddress?.ToString(), camera.Name, ct);

    var client = httpFactory.CreateClient(LarisVMS.Core.Security.NodeTlsTargets.HttpClientName);
    client.Timeout = TimeSpan.FromSeconds(15); // the node's own grab already bounds itself at 10s
    Task<HttpResponseMessage> Request(string purpose)
    {
        var token = MediaToken.IssueFor(purpose, cameraId, key, TimeSpan.FromSeconds(60));
        // See MediaTokenRequest's own doc comment: also sent as ?token= for a node that hasn't updated yet.
        var nodeUri = $"http://{ip}:{port}/snapshot/{cameraId}?token={Uri.EscapeDataString(token)}";
        return client.SendAsync(MediaTokenRequest.Create(HttpMethod.Get, nodeUri, token), HttpCompletionOption.ResponseHeadersRead, ct);
    }
    HttpResponseMessage nodeResponse;
    try
    {
        nodeResponse = await Request(raw ? MediaToken.Purposes.SnapshotRaw : MediaToken.Purposes.Snapshot);
        // A node older than raw-snapshot tokens refuses one; its plain snapshot is the raw frame.
        if (raw && nodeResponse.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            nodeResponse.Dispose();
            nodeResponse = await Request(MediaToken.Purposes.Snapshot);
        }
    }
    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Problem(Loc.T("api.timedOutWaitingForThe"),
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(NodeUnreachable(ctx, ex), statusCode: StatusCodes.Status502BadGateway);
    }

    if (!nodeResponse.IsSuccessStatusCode) return Results.StatusCode((int)nodeResponse.StatusCode);

    return Results.Stream(await nodeResponse.Content.ReadAsStreamAsync(ct), "image/jpeg");
}).RequireAuthorization("Cameras.Edit");

// ── PTZ (M18 "basic PTZ") ────────────────────────────────────────────────────
// Cameras.View, not .Edit — these controls appear on the Live page itself (same gate the page's own
// tiles already need), narrowed per-camera by CameraAccessActions.Ptz exactly the way the export
// trigger above narrows Exports.View by CameraAccessActions.Export. Called directly against the
// camera's own ONVIF PTZ service (IPtzService, using the same "onvif" named HttpClient probing
// already uses) — no node hop, since a PTZ command is a quick request/response, not a long-lived
// session the way live view or event polling are.
var ptzApi = app.MapGroup("/api/cameras/{cameraId:guid}/ptz").RequireAuthorization("Cameras.View");
var ptzRoutes = new ApiRoutes(ptzApi, app.MapGroup("/api/v1/cameras/{cameraId:guid}/ptz").RequireAuthorization("Cameras.View"));

// Roles/permissions overhaul, pass 4: after the existing CameraAccessActions.Ptz check, a requester
// whose held roles carry a PTZ priority (RoleProfile.PtzPriorityLevel) is now subject to priority
// arbitration on top of it — a higher-priority holder locks the camera against lower/equal-priority
// commands until their own lockout window elapses. A requester with no priority at all (every custom
// role by default, plus Investigator/Auditor, Guest/Viewer, API/Integration) skips arbitration
// entirely and keeps today's unrestricted first-come behavior — the deliberate migration-safety
// property that leaves every pre-existing deployment's PTZ behavior unchanged until an admin opts a
// role in.
ptzRoutes.Post("/move", async (HttpContext ctx, Guid cameraId, PtzMoveRequest request,
    IPtzService ptzService, ICameraAccessService cameraAccess, IPtzArbitrationService arbitration,
    IPtzPriorityResolver priorityResolver, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Ptz, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePtzAccess"), statusCode: StatusCodes.Status403Forbidden);

    var userId = ctx.User.ActorId() ?? string.Empty;
    var priority = await priorityResolver.GetPtzPriorityAsync(ctx.User, ct);
    var now = DateTime.UtcNow;

    if (priority is { } p)
    {
        var decision = arbitration.TryAcquire(cameraId, userId, p.PriorityLevel, now);
        if (!decision.Granted)
            return Results.Problem(Loc.T("api.anotherOperatorWithHigherPtz"),
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?> { ["retryAfterSeconds"] = decision.RetryAfterSeconds });
    }

    try
    {
        var moved = await ptzService.MoveAsync(cameraId, request.PanX, request.TiltY, request.ZoomX, ct);
        if (!moved)
            return Results.Problem(Loc.T("api.thisCameraDoesntSupportPtz"),
                statusCode: StatusCodes.Status400BadRequest);

        // Only on an actual successful move, never on a mere view — matches "viewing does not reset
        // the timer."
        if (priority is { } granted) arbitration.RecordCommand(cameraId, userId, granted.PriorityLevel, granted.LockoutSeconds, now);
        return Results.Ok();
    }
    catch (OnvifFaultException ex)
    {
        return Results.Problem(Loc.T("api.cameraRejectedThePtzCommand", new { message = ex.Message }), statusCode: StatusCodes.Status502BadGateway);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(Loc.T("api.couldNotReachTheCamera"), statusCode: StatusCodes.Status502BadGateway);
    }
});

// Same arbitration check as /move (an unrelated lower-priority stray stop must not interrupt an
// active higher-priority hold) but never calls RecordCommand or releases the hold — lockout is
// strictly time-based, never released early by stopping.
ptzRoutes.Post("/stop", async (HttpContext ctx, Guid cameraId,
    IPtzService ptzService, ICameraAccessService cameraAccess, IPtzArbitrationService arbitration,
    IPtzPriorityResolver priorityResolver, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Ptz, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePtzAccess"), statusCode: StatusCodes.Status403Forbidden);

    var userId = ctx.User.ActorId() ?? string.Empty;
    var priority = await priorityResolver.GetPtzPriorityAsync(ctx.User, ct);
    if (priority is { } p)
    {
        var decision = arbitration.TryAcquire(cameraId, userId, p.PriorityLevel, DateTime.UtcNow);
        if (!decision.Granted)
            return Results.Problem(Loc.T("api.anotherOperatorWithHigherPtz"),
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?> { ["retryAfterSeconds"] = decision.RetryAfterSeconds });
    }

    try
    {
        await ptzService.StopAsync(cameraId, ct);
        return Results.Ok();
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(Loc.T("api.couldNotReachTheCamera"), statusCode: StatusCodes.Status502BadGateway);
    }
});

// ── Device settings ──────────────────────────────────────────────────────────
// The camera's own encoder, imaging, and audio configuration, read and written live over ONVIF
// (ICameraDeviceSettingsService) — called straight from Web like PTZ, no node hop. Cameras.Edit plus
// per-camera CameraAccessActions.Configure, same as the snapshot endpoint. After a stream or audio
// change the service re-probes the camera, and the endpoint nudges the recording node to reconcile
// now instead of on its next 30s poll, so the new stream format is picked up within seconds.
var deviceSettingsApi = app.MapGroup("/api/cameras/{cameraId:guid}/device-settings").RequireAuthorization("Cameras.Edit");

static async Task<IResult> DeviceSettingsCall(Func<Task<IResult>> action)
{
    try { return await action(); }
    catch (KeyNotFoundException) { return Results.Problem(Loc.T("api.cameraNotFound"), statusCode: StatusCodes.Status404NotFound); }
    catch (DeviceSettingsValidationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
    catch (DeviceSettingsUnavailableException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (OnvifFaultException ex) { return Results.Problem(Loc.T("api.theCameraRejectedTheRequest", new { message = ex.Message }), statusCode: StatusCodes.Status502BadGateway); }
    catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
    {
        return Results.Problem(Loc.T("api.theCameraDidntRespondIn"), statusCode: StatusCodes.Status502BadGateway);
    }
    catch (HttpRequestException) { return Results.Problem(Loc.T("api.couldntReachTheCamera"), statusCode: StatusCodes.Status502BadGateway); }
}

// Browser-supplied text bound for the log: one line, bounded, so it can't forge entries.
// Ends a relayed live stream once its viewer may no longer watch that camera: the check every
// page and ticket makes, against the database (CameraAccessService reads a user's roles fresh).
// Each check has its own service scope: the request's database context may be in use by the relay.
static async Task RecheckLiveAccessAsync(HttpContext ctx, Guid cameraId, CameraAccessActions action, CancellationTokenSource relay)
{
    var user = ctx.User;
    var scopes = ctx.RequestServices.GetRequiredService<IServiceScopeFactory>();
    var logger = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("LiveAccess");
    try
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(relay.Token))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var accessible = await scope.ServiceProvider.GetRequiredService<ICameraAccessService>()
                    .GetAccessibleCameraIdsAsync(user, action, relay.Token);
                if (accessible is not null && !accessible.Contains(cameraId))
                {
                    await relay.CancelAsync();
                    return;
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
            {
                logger.LogWarning(ex, "Could not recheck access to camera {CameraId}; trying again in a minute.", cameraId);
            }
        }
    }
    catch (OperationCanceledException) { /* the stream ended */ }
    catch (ObjectDisposedException) { /* the request's services are gone: the stream ended */ }
}

static string? LogSafe(string? value) =>
    value is null ? null : new string(value.Take(200).Select(c => char.IsControl(c) ? ' ' : c).ToArray());

// What the browser is told when the server can't reach a recorder node: the error itself (with the
// node's internal address) goes to the server log, not to the client.
// Faces: the named people an Activity request narrows to (repeated ?person=), at most 50.
static List<Guid> ActivityPeople(HttpContext ctx) =>
    [.. ctx.Request.Query["person"].Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).Distinct().Take(50)];

static string NodeUnreachable(HttpContext context, Exception ex)
{
    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("NodeRelay")
        .LogWarning(ex, "Could not reach the recorder node for {Path}: {Message}", context.Request.Path, ex.Message);
    return Loc.T("api.couldNotReachTheRecorder");
}

static async Task<IResult?> DeviceSettingsForbidden(HttpContext ctx, ICameraAccessService cameraAccess, IEnumerable<Guid> cameraIds, CancellationToken ct)
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Configure, ct);
    return accessible is not null && cameraIds.Any(id => !accessible.Contains(id))
        ? Results.Problem(Loc.T("api.youDontHaveConfigurationAccess"), statusCode: StatusCodes.Status403Forbidden)
        : null;
}

static async Task ReconcileCameraNodesAsync(IEnumerable<Guid> cameraIds, ICameraService cameraService,
    LarisVMS.Web.Services.MediaRoutingService routing, LarisVMS.Web.Services.NodeControlClient nodeControl, CancellationToken ct)
{
    var nodes = new Dictionary<Guid, Node>();
    foreach (var id in cameraIds)
    {
        if (await routing.GetEffectiveRecordingNodeAsync(await cameraService.GetAsync(id, ct), ct) is { } node) nodes.TryAdd(node.Id, node);
    }
    // Best effort: a node that can't be reached still picks the change up on its next poll.
    foreach (var node in nodes.Values) await nodeControl.TriggerReconcileAsync(node, ct);
}

static Task AuditDeviceSettingsAsync(IAuditService audit, HttpContext ctx, string details, CancellationToken ct)
    => audit.LogAsync("Camera.DeviceSettings", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), details, ct);

static string DescribeChange(object change) => System.Text.Json.JsonSerializer.Serialize(change,
    new System.Text.Json.JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

deviceSettingsApi.MapGet("", async (HttpContext ctx, Guid cameraId, ICameraDeviceSettingsService deviceSettings,
    ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    if (await DeviceSettingsForbidden(ctx, cameraAccess, [cameraId], ct) is { } forbidden) return forbidden;
    return await DeviceSettingsCall(async () => await deviceSettings.GetAsync(cameraId, ct) is { } dto
        ? Results.Json(dto)
        : Results.Problem(Loc.T("api.cameraNotFound"), statusCode: StatusCodes.Status404NotFound));
});

deviceSettingsApi.MapPut("/video/{role}", async (HttpContext ctx, Guid cameraId, string role, VideoEncoderValues change,
    ICameraDeviceSettingsService deviceSettings, ICameraAccessService cameraAccess, ICameraService cameraService,
    LarisVMS.Web.Services.MediaRoutingService routing, LarisVMS.Web.Services.NodeControlClient nodeControl,
    IAuditService audit, CancellationToken ct) =>
{
    if (await DeviceSettingsForbidden(ctx, cameraAccess, [cameraId], ct) is { } forbidden) return forbidden;
    return await DeviceSettingsCall(async () =>
    {
        await deviceSettings.UpdateVideoAsync(cameraId, role, change, ct);
        await AuditDeviceSettingsAsync(audit, ctx, $"Camera {cameraId}: {role} stream encoder set to {DescribeChange(change)}", ct);
        await ReconcileCameraNodesAsync([cameraId], cameraService, routing, nodeControl, ct);
        return Results.NoContent();
    });
});

deviceSettingsApi.MapPut("/image", async (HttpContext ctx, Guid cameraId, ImageSettingsValues change,
    ICameraDeviceSettingsService deviceSettings, ICameraAccessService cameraAccess, IAuditService audit, CancellationToken ct) =>
{
    if (await DeviceSettingsForbidden(ctx, cameraAccess, [cameraId], ct) is { } forbidden) return forbidden;
    return await DeviceSettingsCall(async () =>
    {
        await deviceSettings.UpdateImageAsync(cameraId, change, ct);
        await AuditDeviceSettingsAsync(audit, ctx, $"Camera {cameraId}: image settings set to {DescribeChange(change)}", ct);
        return Results.NoContent();
    });
});

deviceSettingsApi.MapPut("/audio/{configToken}", async (HttpContext ctx, Guid cameraId, string configToken, AudioEncoderValues change,
    ICameraDeviceSettingsService deviceSettings, ICameraAccessService cameraAccess, ICameraService cameraService,
    LarisVMS.Web.Services.MediaRoutingService routing, LarisVMS.Web.Services.NodeControlClient nodeControl,
    IAuditService audit, CancellationToken ct) =>
{
    if (await DeviceSettingsForbidden(ctx, cameraAccess, [cameraId], ct) is { } forbidden) return forbidden;
    return await DeviceSettingsCall(async () =>
    {
        await deviceSettings.UpdateAudioAsync(cameraId, configToken, change, ct);
        await AuditDeviceSettingsAsync(audit, ctx, $"Camera {cameraId}: audio encoder set to {DescribeChange(change)}", ct);
        await ReconcileCameraNodesAsync([cameraId], cameraService, routing, nodeControl, ct);
        return Results.NoContent();
    });
});

// Other cameras of the same make and model this user can configure — the bulk-apply target list.
deviceSettingsApi.MapGet("/peers", async (HttpContext ctx, Guid cameraId, ICameraDeviceSettingsService deviceSettings,
    ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    if (await DeviceSettingsForbidden(ctx, cameraAccess, [cameraId], ct) is { } forbidden) return forbidden;
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Configure, ct);
    var peers = await deviceSettings.GetSameModelPeersAsync(cameraId, ct);
    return Results.Json(accessible is null ? peers : peers.Where(p => accessible.Contains(p.CameraId)).ToList());
});

// One change applied to several cameras of the same make and model. Cameras this user can't configure
// are reported as failed and never touched; the rest each get their own result.
app.MapPost("/api/device-settings/bulk", async (HttpContext ctx, BulkDeviceSettingsRequest request,
    ICameraDeviceSettingsService deviceSettings, ICameraAccessService cameraAccess, ICameraService cameraService,
    LarisVMS.Web.Services.MediaRoutingService routing, LarisVMS.Web.Services.NodeControlClient nodeControl,
    IAuditService audit, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Configure, ct);
    var allowed = request.CameraIds.Distinct().Where(id => accessible is null || accessible.Contains(id)).ToList();
    var denied = request.CameraIds.Distinct().Except(allowed).ToList();
    if (allowed.Count == 0)
        return Results.Problem(Loc.T("api.youDontHaveConfigurationAccess2"), statusCode: StatusCodes.Status403Forbidden);

    return await DeviceSettingsCall(async () =>
    {
        var results = (await deviceSettings.ApplyBulkAsync(request with { CameraIds = allowed }, ct)).ToList();
        foreach (var id in denied)
        {
            var name = (await cameraService.GetAsync(id, ct))?.Name ?? id.ToString();
            results.Add(new BulkDeviceSettingsCameraResult(id, name, BulkDeviceSettingsStatus.Failed,
                ["You don't have configuration access to this camera."]));
        }

        var changed = results.Where(r => r.Status is BulkDeviceSettingsStatus.Applied or BulkDeviceSettingsStatus.Partial).ToList();
        await AuditDeviceSettingsAsync(audit, ctx,
            $"Bulk device settings applied to {changed.Count} of {results.Count} camera(s) ({string.Join(", ", changed.Select(r => r.CameraName))}): " +
            DescribeChange(new { request.Video, request.Image, request.Audio }), ct);
        if (request.Video is { Count: > 0 } || request.Audio is not null)
            await ReconcileCameraNodesAsync(changed.Select(r => r.CameraId), cameraService, routing, nodeControl, ct);
        return Results.Json(results);
    });
}).RequireAuthorization("Cameras.Edit");

// ── Zones (M8) ────────────────────────────────────────────────────────────────
// Cameras.Edit throughout — drawing/editing zones is camera configuration, same gate as the
// snapshot endpoint above that feeds the editor's background image.
var zonesApi = app.MapGroup("/api/cameras/{cameraId:guid}/zones").RequireAuthorization("Cameras.Edit").RequireCameraConfigure().AuditChanges("Camera.ConfigChanged");

// Per-camera privacy-mask options (zones page, Privacy masks view). BlocksDetections: whether a mask also
// stops detections inside it — off by default, stored as a camera override of Privacy.BlocksDetections
// (removed rather than stored as "false", so a node/global default still applies when off).
app.MapGet("/api/cameras/{cameraId:guid}/privacy-settings", async (Guid cameraId, ISettingsResolver settings, CancellationToken ct) =>
    Results.Json(new { blocksDetections = await settings.GetAsync("Privacy.BlocksDetections", false, cameraId: cameraId, ct: ct) })
).RequireAuthorization("Cameras.Edit").RequireCameraConfigure();

app.MapPut("/api/cameras/{cameraId:guid}/privacy-settings", async (HttpContext ctx, Guid cameraId, PrivacySettingsRequest request,
    ISettingsResolver settings, IAuditService auditService, CancellationToken ct) =>
{
    await settings.SetOverrideAsync(SettingScope.Camera, cameraId, "Privacy.BlocksDetections",
        request.BlocksDetections ? "true" : null, ctx.User.Identity?.Name, ct);
    await auditService.LogAsync("Camera.PrivacySettings", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(),
        $"Camera {cameraId}: privacy masks {(request.BlocksDetections ? "block" : "don't block")} detections", ct);
    return Results.NoContent();
}).RequireAuthorization("Cameras.Edit").RequireCameraConfigure();

zonesApi.MapGet("", async (Guid cameraId, IZoneService zones, CancellationToken ct) =>
    Results.Json((await zones.ListAsync(cameraId, ct)).Select(ToZoneDto)));

zonesApi.MapPost("", async (Guid cameraId, SaveZoneRequest request, IZoneService zones, CancellationToken ct) =>
{
    if (!Enum.TryParse<ZoneKind>(request.Kind, out var kind)) return Results.BadRequest(Loc.T("api.invalidZoneKind"));
    var zone = await zones.CreateAsync(cameraId, request.Name, kind, request.PolygonJson, request.Sensitivity, ct);
    return Results.Json(ToZoneDto(zone));
});

// Not nested under {cameraId} — an update/delete only needs the zone's own id, and nesting it would
// just be one more value the client has to keep in sync with no actual authorization benefit (the
// zone's real owning camera is read from the row itself, not trusted from the URL).
var zoneApi = app.MapGroup("/api/zones/{id:guid}").RequireAuthorization("Cameras.Edit").RequireCameraConfigure(LarisVMS.Web.Services.CameraConfigureFilter.ZoneOwner).AuditChanges("Camera.ConfigChanged");

zoneApi.MapPut("", async (Guid id, SaveZoneRequest request, IZoneService zones, CancellationToken ct) =>
{
    if (!Enum.TryParse<ZoneKind>(request.Kind, out var kind)) return Results.BadRequest(Loc.T("api.invalidZoneKind"));
    await zones.UpdateAsync(id, request.Name, kind, request.PolygonJson, request.Sensitivity, request.IsEnabled, ct);
    return Results.Ok();
});

zoneApi.MapDelete("", async (Guid id, IZoneService zones, CancellationToken ct) =>
{
    await zones.DeleteAsync(id, ct);
    return Results.Ok();
});

// Speed traps (Cameras → Speed traps). Cameras.Edit throughout, same as zones. Saving one changes the
// camera's node config, which restarts its detection pipeline on the next config poll.
var speedTrapsApi = app.MapGroup("/api/cameras/{cameraId:guid}/speed-traps").RequireAuthorization("Cameras.Edit").RequireCameraConfigure();

speedTrapsApi.MapGet("", async (Guid cameraId, ISpeedTrapService traps, CancellationToken ct) =>
    Results.Json((await traps.ListAsync(cameraId, ct)).Select(ToSpeedTrapDto)));

speedTrapsApi.MapPost("", async (HttpContext ctx, Guid cameraId, SaveSpeedTrapRequest request, ISpeedTrapService traps,
    ICameraService cameraService, IAuditService auditService, CancellationToken ct) =>
{
    if (await cameraService.GetAsync(cameraId, ct) is null) return Results.NotFound();
    if (ValidateSpeedTrap(request) is { } error) return Results.BadRequest(error);
    var trap = await traps.CreateAsync(cameraId, request.Name.Trim(), request.GatesJson, request.DistanceMeters, request.SpeedLimitKph, ct);
    await auditService.LogAsync("SpeedTrap.Create", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), $"Camera {cameraId}: speed trap \"{trap.Name}\"", ct);
    return Results.Json(ToSpeedTrapDto(trap));
});

var speedTrapApi = app.MapGroup("/api/speed-traps/{id:guid}").RequireAuthorization("Cameras.Edit").RequireCameraConfigure(LarisVMS.Web.Services.CameraConfigureFilter.SpeedTrapOwner);

speedTrapApi.MapPut("", async (HttpContext ctx, Guid id, SaveSpeedTrapRequest request, ISpeedTrapService traps,
    IAuditService auditService, CancellationToken ct) =>
{
    if (ValidateSpeedTrap(request) is { } error) return Results.BadRequest(error);
    if (await traps.GetAsync(id, ct) is null) return Results.NotFound();
    await traps.UpdateAsync(id, request.Name.Trim(), request.GatesJson, request.DistanceMeters, request.IsEnabled, request.SpeedLimitKph, ct);
    await auditService.LogAsync("SpeedTrap.Update", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), $"Speed trap \"{request.Name.Trim()}\"", ct);
    return Results.Ok();
});

speedTrapApi.MapDelete("", async (HttpContext ctx, Guid id, ISpeedTrapService traps, IAuditService auditService, CancellationToken ct) =>
{
    var trap = await traps.GetAsync(id, ct);
    if (trap is null) return Results.Ok();
    await traps.DeleteAsync(id, ct);
    await auditService.LogAsync("SpeedTrap.Delete", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), $"Speed trap \"{trap.Name}\"", ct);
    return Results.Ok();
});

static SpeedTrapDto ToSpeedTrapDto(SpeedTrap t) => new(t.Id, t.CameraId, t.Name, t.GatesJson, t.DistanceMeters, t.IsEnabled, t.SpeedLimitKph);

static string? ValidateSpeedTrap(SaveSpeedTrapRequest r)
{
    if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Trim().Length > 100) return Loc.T("api.enterANameUpTo");
    if ((r.GatesJson?.Length ?? 0) > 1000) return Loc.T("api.theGateLinesCouldntBe");
    if (r.SpeedLimitKph is { } limit && (!double.IsFinite(limit) || limit <= 0 || limit > 400))
        return Loc.T("api.enterASpeedLimitAbove");
    return SpeedTrapGates.Validate(r.GatesJson, r.DistanceMeters);
}

// See ZoneDto's own doc comment: Kind must be projected to its string name explicitly — the entity
// itself has no [JsonConverter] and this app has no global JsonStringEnumConverter, so returning a
// Zone directly (as these endpoints did before this fix) silently serialized Kind as a bare integer.
static ZoneDto ToZoneDto(Zone z) => new(z.Id, z.CameraId, z.Name, z.Kind.ToString(), z.PolygonJson, z.Sensitivity, z.IsEnabled);

// ── Motion region: Polygon/Grid mode + grid mask (pass 3c-2) ────────────────────
// Cameras.Edit throughout, same gate as Zones/snapshot above — switching the active masking method
// or editing the grid mask is camera configuration. Read by both the Zones and MotionGrid editors
// (each needs to know whether it's the currently active method, to show its own "not active" banner).
var motionRegionApi = app.MapGroup("/api/cameras/{cameraId:guid}/motion-region").RequireAuthorization("Cameras.Edit").RequireCameraConfigure().AuditChanges("Camera.ConfigChanged");

motionRegionApi.MapGet("", async (Guid cameraId, ICameraService cameraService, CancellationToken ct) =>
{
    var camera = await cameraService.GetAsync(cameraId, ct);
    if (camera is null) return Results.NotFound();
    return Results.Json(new MotionRegionDto(camera.MotionRegionMode.ToString(), camera.MotionGridSize, camera.MotionGridMask, camera.MotionGridSensitivity));
});

motionRegionApi.MapPut("/mode", async (Guid cameraId, SetMotionRegionModeRequest request, ICameraService cameraService, CancellationToken ct) =>
{
    if (!Enum.TryParse<MotionRegionMode>(request.Mode, out var mode)) return Results.BadRequest(Loc.T("api.invalidMode"));
    await cameraService.SetMotionRegionModeAsync(cameraId, mode, ct);
    return Results.Ok();
});

motionRegionApi.MapPut("/grid", async (Guid cameraId, SaveMotionGridRequest request, ICameraService cameraService, CancellationToken ct) =>
{
    // 16/32/64 only — a client sending anything else is a bug worth surfacing, not silently clamping.
    if (request.GridSize is not (16 or 32 or 64)) return Results.BadRequest(Loc.T("api.gridSizeMustBe16"));
    if (request.Sensitivity is < 0 or > 1) return Results.BadRequest(Loc.T("api.sensitivityMustBeBetween0"));
    await cameraService.SaveMotionGridAsync(cameraId, request.GridSize, request.Mask, request.Sensitivity, ct);
    return Results.Ok();
});

// ── Event tag rules (M8 pass 8) ──────────────────────────────────────────────
// Same shape as Zones above: nested-under-camera for list/create (needs the camera to attach to and
// to scope observed-topics), flat by-id for update/delete. Cameras.Edit throughout — configuring
// which ONVIF topics drive recording/tagging is camera configuration, same as drawing a zone.
var eventTagRulesApi = app.MapGroup("/api/cameras/{cameraId:guid}/event-tag-rules").RequireAuthorization("Cameras.Edit").RequireCameraConfigure().AuditChanges("Camera.ConfigChanged");

eventTagRulesApi.MapGet("", async (Guid cameraId, IEventTagRuleService rules, CancellationToken ct) =>
    Results.Json((await rules.ListAsync(cameraId, ct)).Select(r => new EventTagRuleDto(
        r.Id, r.CameraId, r.Name, r.StartTopic, r.StopTopic, r.ColorHex, r.DrivesRecording, r.IsEnabled))));

eventTagRulesApi.MapPost("", async (Guid cameraId, SaveEventTagRuleRequest request, IEventTagRuleService rules, CancellationToken ct) =>
{
    var rule = await rules.CreateAsync(cameraId, request.Name, request.StartTopic, request.StopTopic,
        request.ColorHex, request.DrivesRecording, ct);
    return Results.Json(new EventTagRuleDto(rule.Id, rule.CameraId, rule.Name, rule.StartTopic, rule.StopTopic,
        rule.ColorHex, rule.DrivesRecording, rule.IsEnabled));
});

eventTagRulesApi.MapGet("/observed-topics", async (Guid cameraId, IEventTagRuleService rules, CancellationToken ct) =>
    Results.Json(await rules.ListObservedTopicsAsync(cameraId, ct)));

// Not nested under {cameraId} — same reasoning as the flat /api/zones/{id} group: an update/delete
// only needs the rule's own id, its owning camera is read from the row itself.
var eventTagRuleApi = app.MapGroup("/api/event-tag-rules/{id:guid}").RequireAuthorization("Cameras.Edit").RequireCameraConfigure(LarisVMS.Web.Services.CameraConfigureFilter.EventTagRuleOwner).AuditChanges("Camera.ConfigChanged");

eventTagRuleApi.MapPut("", async (Guid id, SaveEventTagRuleRequest request, IEventTagRuleService rules, CancellationToken ct) =>
{
    await rules.UpdateAsync(id, request.Name, request.StartTopic, request.StopTopic,
        request.ColorHex, request.DrivesRecording, request.IsEnabled, ct);
    return Results.Ok();
});

eventTagRuleApi.MapDelete("", async (Guid id, IEventTagRuleService rules, CancellationToken ct) =>
{
    await rules.DeleteAsync(id, ct);
    return Results.Ok();
});

// ── Schedule windows (M8 Schedule mode) ──────────────────────────────────────
// Same shape as Zones/Event tag rules above: nested-under-camera for list/create, flat by-id for
// update/delete. Cameras.Edit throughout — same reasoning as those two.
var scheduleWindowsApi = app.MapGroup("/api/cameras/{cameraId:guid}/schedule-windows").RequireAuthorization("Cameras.Edit").RequireCameraConfigure().AuditChanges("Camera.ConfigChanged");

scheduleWindowsApi.MapGet("", async (Guid cameraId, IScheduleWindowService windows, CancellationToken ct) =>
    Results.Json(await windows.ListAsync(cameraId, ct)));

scheduleWindowsApi.MapPost("", async (Guid cameraId, SaveScheduleWindowRequest request, IScheduleWindowService windows, CancellationToken ct) =>
{
    if (!Enum.TryParse<DayOfWeekFlags>(request.Days, ignoreCase: true, out var days)) return Results.BadRequest(Loc.T("api.invalidDayFlags"));
    var window = await windows.CreateAsync(cameraId, days, request.StartTime, request.EndTime, ct);
    return Results.Json(window);
});

// Not nested under {cameraId} — same reasoning as the flat /api/zones/{id} group.
var scheduleWindowApi = app.MapGroup("/api/schedule-windows/{id:guid}").RequireAuthorization("Cameras.Edit").RequireCameraConfigure(LarisVMS.Web.Services.CameraConfigureFilter.ScheduleWindowOwner).AuditChanges("Camera.ConfigChanged");

scheduleWindowApi.MapPut("", async (Guid id, SaveScheduleWindowRequest request, IScheduleWindowService windows, CancellationToken ct) =>
{
    if (!Enum.TryParse<DayOfWeekFlags>(request.Days, ignoreCase: true, out var days)) return Results.BadRequest(Loc.T("api.invalidDayFlags"));
    await windows.UpdateAsync(id, days, request.StartTime, request.EndTime, request.IsEnabled, ct);
    return Results.Ok();
});

scheduleWindowApi.MapDelete("", async (Guid id, IScheduleWindowService windows, CancellationToken ct) =>
{
    await windows.DeleteAsync(id, ct);
    return Results.Ok();
});

// ── Playback & timeline (M7) ─────────────────────────────────────────────────
// GetBucketsAsync/GetSegmentsAsync are plain DB reads (no node involved). /playback-segment
// mirrors /live's proxy shape above — the browser never talks to a node directly, this process
// relays the bytes — but over a plain HTTP GET instead of a WebSocket, and authorizes exactly one
// segment file per request via MediaToken.IssueForSegment rather than a whole camera's live feed.
var playbackApi = app.MapGroup("/api/cameras/{cameraId:guid}").RequireAuthorization("Playback.View");
var playbackRoutes = new ApiRoutes(playbackApi, app.MapGroup("/api/v1/cameras/{cameraId:guid}").RequireAuthorization("Playback.View"));

// Both narrowed by CameraAccess — this is the data that drives the timeline strip and segment
// fetches for one specific camera, i.e. the same "can this principal actually review this camera's
// footage" question /playback-segment itself has to answer. Previously relied on the group's global
// Playback.View gate alone, same gap as /playback-segment's own (see that endpoint's own comment).
playbackRoutes.Get("/timeline", async (HttpContext ctx, Guid cameraId, DateTime from, DateTime to, int? buckets,
    ITimelineService timeline, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);
    return Results.Json(await timeline.GetBucketsAsync(cameraId, from, to, buckets ?? 200, ct));
});

playbackRoutes.Get("/segments", async (HttpContext ctx, Guid cameraId, DateTime from, DateTime to,
    ITimelineService timeline, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);
    return Results.Json(await timeline.GetSegmentsAsync(cameraId, from, to, ct));
});

// Activity heatmap: when, by time of day, each type of event happens on this camera. Repeated
// ?sel= values choose event types ("Animal") or labels ("Animal:cat"); none means the default.
playbackRoutes.Get("/activity", async (HttpContext ctx, Guid cameraId, string? range, string? view,
    IActivityService activity, ICameraAccessService cameraAccess, IPermissionService permissions, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);
    // Faces: ?person= narrows to those named people (Faces.View only).
    if (ActivityPeople(ctx) is { Count: > 0 } people)
    {
        if (!(await permissions.GetGrantedAsync(ctx.User, ct)).Has("Faces", "View")) return Results.Forbid();
        var personHeatmap = await activity.GetPersonHeatmapAsync(cameraId, accessible, range, view, people, ct);
        return personHeatmap is null ? Results.NotFound() : Results.Json(personHeatmap);
    }
    var selection = ctx.Request.Query["sel"].Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Take(200).ToList();
    var heatmap = await activity.GetHeatmapAsync(cameraId, accessible, range, view, selection, ct);
    return heatmap is null ? Results.NotFound() : Results.Json(heatmap);
});

// Faces: the paths named people walked (Activity → Scene → Show paths), kept as long as the activity history.
playbackRoutes.Get("/person-paths", async (HttpContext ctx, Guid cameraId, string? range, int? fromHour, int? toHour,
    IActivityService activity, ICameraAccessService cameraAccess, IPermissionService permissions, CancellationToken ct) =>
{
    if (!(await permissions.GetGrantedAsync(ctx.User, ct)).Has("Faces", "View")) return Results.Forbid();
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);
    if (ActivityPeople(ctx) is not { Count: > 0 } people) return Results.BadRequest();
    var paths = await activity.GetPersonPathsAsync(cameraId, accessible, range, people, fromHour, toHour, 500, ct);
    return paths is null ? Results.NotFound() : Results.Json(paths);
});

// Scene heatmap: where in the camera's picture objects moved, or grid motion happened, over a range.
// Repeated ?cat= values narrow objects to categories. Cached 5 minutes per question: the history only
// changes hourly, and the page is often reopened or flipped between options.
playbackApi.MapGet("/scene-heat", async (HttpContext ctx, Guid cameraId, string? range, string? source, int? fromHour, int? toHour,
    IActivityService activity, ICameraAccessService cameraAccess, IPermissionService permissions, ApplicationDbContext db,
    IMemoryCache cache, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);
    var categories = ctx.Request.Query["cat"].Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Take(10).Order().ToList();
    // A reset changes the camera's generation, so the cleared map shows at once.
    var generation = cache.TryGetValue($"scene-heat-gen|{cameraId}", out long gen) ? gen : 0;
    // Faces: ?person= is where those named people walked (Faces.View only), never cached.
    var people = ActivityPeople(ctx);
    if (people.Count > 0 && !(await permissions.GetGrantedAsync(ctx.User, ct)).Has("Faces", "View")) return Results.Forbid();
    var key = $"scene-heat|{cameraId}|{generation}|{range}|{source}|{fromHour}|{toHour}|{string.Join(',', categories)}";
    SceneHeatDto? heat;
    if (people.Count > 0)
    {
        heat = await activity.GetPersonSceneHeatAsync(cameraId, accessible, range, people, fromHour, toHour, ct);
    }
    else if (!cache.TryGetValue(key, out heat))
    {
        heat = await activity.GetSceneHeatAsync(cameraId, accessible, range, source, categories, fromHour, toHour, ct);
        if (heat is not null) cache.Set(key, heat, TimeSpan.FromMinutes(5));
    }
    if (heat is null) return Results.NotFound();

    // Per viewer and always current, so not part of the cached answer: whether a picture was uploaded
    // for under the heat, and whether this viewer may change it (Cameras.Edit and Configure access).
    var uploaded = await db.CameraSceneImages.AsNoTracking().Where(i => i.CameraId == cameraId)
        .Select(i => (DateTime?)i.UploadedUtc).FirstOrDefaultAsync(ct);
    var configurable = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Configure, ct);
    var canChange = (await permissions.GetGrantedAsync(ctx.User, ct)).Has("Cameras", "Edit")
        && (configurable is null || configurable.Contains(cameraId));
    return Results.Json(heat with
    {
        HasCustomBackground = uploaded is not null,
        CanChangeBackground = canChange,
        BackgroundVersion = uploaded?.Ticks ?? 0,
    });
});

// The picture under the scene heatmap: one uploaded for this camera, or else a sharp frame (1920 px)
// from its latest recording — the hover thumbnail the page used before is only 150 px across.
playbackApi.MapGet("/scene-background", async (HttpContext ctx, Guid cameraId, ApplicationDbContext db, ITimelineService timeline,
    ICameraAccessService cameraAccess, IHttpClientFactory httpFactory, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);

    var uploaded = await db.CameraSceneImages.AsNoTracking().Where(i => i.CameraId == cameraId)
        .Select(i => new { i.Image, i.ContentType }).FirstOrDefaultAsync(ct);
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    // An hour: the page adds the upload's version to the address, so a new upload still shows at once.
    ctx.Response.Headers.CacheControl = "private, max-age=3600";
    if (uploaded is not null) return Results.File(uploaded.Image, uploaded.ContentType);
    return await ProxyThumbnailAsync(cameraId, await timeline.GetLatestThumbnailInfoAsync(cameraId, ct), httpFactory, ct, ctx,
        longLivedCache: false, maxDimension: 1920, quality: 3);
});

// Starting the scene heatmap over (the camera was moved or re-aimed): camera configuration too.
app.MapPost("/api/cameras/{cameraId:guid}/scene-heat/reset", async (HttpContext ctx, Guid cameraId, ApplicationDbContext db,
    ISettingsResolver settings, IAuditService auditService, IMemoryCache cache, CancellationToken ct) =>
{
    if (!await db.Cameras.AnyAsync(c => c.Id == cameraId, ct)) return Results.NotFound();
    var now = DateTime.UtcNow;
    var by = ctx.User.Identity?.Name;
    await settings.SetOverrideAsync(SettingScope.Camera, cameraId, SceneHeat.ResetSettingKey,
        now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), by, ct);
    // The stored hours before it are no longer shown; removed to free the space.
    if (db.Database.IsRelational())
        await db.SceneHeatHourlies.Where(s => s.CameraId == cameraId && s.HourUtc < now).ExecuteDeleteAsync(ct);
    else
    {
        db.SceneHeatHourlies.RemoveRange(await db.SceneHeatHourlies.Where(s => s.CameraId == cameraId && s.HourUtc < now).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
    }
    cache.Set($"scene-heat-gen|{cameraId}", now.Ticks);
    await auditService.LogAsync("Camera.SceneHeatReset", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, by,
        ctx.Connection.RemoteIpAddress?.ToString(), $"Camera {cameraId}: scene heatmap reset.", ct);
    return Results.NoContent();
}).RequireAuthorization("Cameras.Edit").RequireCameraConfigure();

// Uploading or removing that picture: camera configuration, like zones and speed traps.
var sceneBackgroundApi = app.MapGroup("/api/cameras/{cameraId:guid}/scene-background")
    .RequireAuthorization("Cameras.Edit").RequireCameraConfigure();

sceneBackgroundApi.MapPut("", async (HttpContext ctx, Guid cameraId, SceneBackgroundUpload upload, ApplicationDbContext db,
    IAuditService auditService, CancellationToken ct) =>
{
    byte[] image;
    try { image = Convert.FromBase64String(upload.ImageBase64 ?? ""); }
    catch (FormatException) { return Results.Problem(Loc.T("api.thatIsntAValidImage"), statusCode: StatusCodes.Status400BadRequest); }
    if (image.Length == 0 || image.Length > 10 * 1024 * 1024)
        return Results.Problem(Loc.T("api.thePictureMustBeUnder"), statusCode: StatusCodes.Status400BadRequest);
    // From the file's own bytes, never the browser's claim; PNG, JPEG, GIF or WebP only.
    var contentType = LarisVMS.Web.Helpers.SiteMapImage.DetectContentType(image);
    if (contentType is null)
        return Results.Problem(Loc.T("api.useAPngJpegGif"), statusCode: StatusCodes.Status400BadRequest);
    if (upload.Width is <= 0 or > 20000 || upload.Height is <= 0 or > 20000)
        return Results.Problem(Loc.T("api.thatIsntAValidImage"), statusCode: StatusCodes.Status400BadRequest);

    // The heat is laid over the picture edge to edge, so it has to be the camera's own shape.
    var (cols, rows) = await LarisVMS.Infrastructure.Services.SceneHeatRollupService.CameraShapeAsync(db, cameraId, ct);
    if (cols > 0 && rows > 0 && !LarisVMS.Web.Helpers.SceneBackground.ShapeMatches(upload.Width, upload.Height, cols, rows))
        return Results.Problem(Loc.T("api.useAPictureFromThis", new { cols, rows }),
            statusCode: StatusCodes.Status400BadRequest);

    var by = ctx.User.Identity?.Name;
    var row = await db.CameraSceneImages.FirstOrDefaultAsync(i => i.CameraId == cameraId, ct);
    if (row is null)
    {
        row = new CameraSceneImage { CameraId = cameraId };
        db.CameraSceneImages.Add(row);
    }
    row.Image = image;
    row.ContentType = contentType;
    row.Width = upload.Width;
    row.Height = upload.Height;
    row.UploadedUtc = DateTime.UtcNow;
    row.UploadedBy = by;
    await db.SaveChangesAsync(ct);
    await auditService.LogAsync("Camera.SceneBackgroundSet", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, by,
        ctx.Connection.RemoteIpAddress?.ToString(), $"Camera {cameraId}: scene heatmap picture uploaded ({upload.Width} x {upload.Height}).", ct);
    return Results.NoContent();
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16L * 1024 * 1024));

sceneBackgroundApi.MapDelete("", async (HttpContext ctx, Guid cameraId, ApplicationDbContext db, IAuditService auditService, CancellationToken ct) =>
{
    var row = await db.CameraSceneImages.FirstOrDefaultAsync(i => i.CameraId == cameraId, ct);
    if (row is null) return Results.NoContent();
    db.CameraSceneImages.Remove(row);
    await db.SaveChangesAsync(ct);
    await auditService.LogAsync("Camera.SceneBackgroundRemoved", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), $"Camera {cameraId}: scene heatmap picture removed.", ct);
    return Results.NoContent();
});

// ── Map page ─────────────────────────────────────────────────────────────────
// Maps (street or floorplan) with cameras placed on them. Viewing follows Cameras.View, narrowed per
// camera by CameraAccess View like every live surface; placing cameras and managing maps is Cameras.Edit.
var mapsApi = app.MapGroup("/api/maps").RequireAuthorization("Cameras.View");

mapsApi.MapGet("", async (HttpContext ctx, IMapService maps, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.View, ct);
    return Results.Json(new { maps = await maps.ListAsync(accessible, ct), tiles = await maps.GetTileSettingsAsync(ct) });
});

mapsApi.MapGet("/{id:guid}", async (HttpContext ctx, Guid id, IMapService maps, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.View, ct);
    var map = await maps.GetAsync(id, accessible, ct);
    return map is null ? Results.NotFound() : Results.Json(map);
});

mapsApi.MapGet("/{id:guid}/image", async (HttpContext ctx, Guid id, IMapService maps, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    // Same visibility as the map itself.
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.View, ct);
    if (await maps.GetAsync(id, accessible, ct) is null) return Results.NotFound();
    var image = await maps.GetImageAsync(id, ct);
    if (image is not { } img) return Results.NotFound();
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers.CacheControl = "private, max-age=3600";
    return Results.File(img.Image, img.ContentType);
});

mapsApi.MapPost("", async (HttpContext ctx, CreateSiteMapRequest request, IMapService maps, IAuditService auditService, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Name)) return Results.BadRequest(Loc.T("api.aMapNeedsAName"));
    byte[]? image = null;
    if (string.Equals(request.Kind, "Floorplan", StringComparison.OrdinalIgnoreCase))
    {
        if (string.IsNullOrEmpty(request.ImageBase64) || request.ImageWidth is not > 0 || request.ImageHeight is not > 0)
            return Results.BadRequest(Loc.T("api.chooseAFloorplanImage"));
        try { image = Convert.FromBase64String(request.ImageBase64); }
        catch (FormatException) { return Results.BadRequest(Loc.T("api.thatImageCouldntBeRead")); }
        if (image.Length > 10 * 1024 * 1024) return Results.BadRequest(Loc.T("api.floorplanImagesCanBeUp"));
        // By the file's own signature, not the name or the browser's claim. No SVG: it can carry script.
        var detected = SiteMapImage.DetectContentType(image);
        if (detected is null) return Results.BadRequest(Loc.T("api.useAPngJpegWebp"));
        request = request with { ImageContentType = detected };
    }
    var map = await maps.CreateAsync(request, image, ct);
    await auditService.LogAsync("Map.Create", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), $"{map.Kind} map '{map.Name}'", ct);
    return Results.Json(new { id = map.Id });
}).RequireAuthorization("Cameras.Edit")
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16L * 1024 * 1024)); // floor plan images up to 10 MB, as base64

// Map changes go in the audit log like other configuration changes.
static Task AuditMapAsync(HttpContext ctx, IAuditService audit, string action, string? details, CancellationToken ct) =>
    audit.LogAsync(action, ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), details, ct);

mapsApi.MapPut("/{id:guid}", async (HttpContext ctx, Guid id, UpdateSiteMapRequest request, IMapService maps, IAuditService auditService, CancellationToken ct) =>
{
    if (!await maps.UpdateAsync(id, request, ct)) return Results.NotFound();
    await AuditMapAsync(ctx, auditService, "Map.Update", $"Map {id}", ct);
    return Results.NoContent();
}).RequireAuthorization("Cameras.Edit").RequireConfigureEveryCameraOnMap();

mapsApi.MapDelete("/{id:guid}", async (HttpContext ctx, Guid id, IMapService maps, IAuditService auditService, CancellationToken ct) =>
{
    if (!await maps.DeleteAsync(id, ct)) return Results.NotFound();
    await auditService.LogAsync("Map.Delete", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), $"Map {id}", ct);
    return Results.NoContent();
}).RequireAuthorization("Cameras.Edit").RequireConfigureEveryCameraOnMap();

mapsApi.MapPut("/{id:guid}/placements/{cameraId:guid}", async (HttpContext ctx, Guid id, Guid cameraId, SavePlacementRequest request,
    IMapService maps, IAuditService auditService, CancellationToken ct) =>
{
    if (!double.IsFinite(request.Y) || !double.IsFinite(request.X) || !double.IsFinite(request.BearingDeg)
        || !double.IsFinite(request.FovDeg) || !double.IsFinite(request.Range))
        return Results.BadRequest();
    if (!await maps.SavePlacementAsync(id, cameraId, request, ct)) return Results.NotFound();
    await AuditMapAsync(ctx, auditService, "Map.Placement", $"Map {id}, camera {cameraId}", ct);
    return Results.NoContent();
}).RequireAuthorization("Cameras.Edit").RequireCameraConfigure();

mapsApi.MapDelete("/{id:guid}/placements/{cameraId:guid}", async (HttpContext ctx, Guid id, Guid cameraId, IMapService maps,
    IAuditService auditService, CancellationToken ct) =>
{
    if (!await maps.RemovePlacementAsync(id, cameraId, ct)) return Results.NotFound();
    await AuditMapAsync(ctx, auditService, "Map.PlacementRemove", $"Map {id}, camera {cameraId}", ct);
    return Results.NoContent();
}).RequireAuthorization("Cameras.Edit").RequireCameraConfigure();

mapsApi.MapPut("/tile-settings", async (HttpContext ctx, MapTileSettingsDto request, IMapService maps, IAuditService auditService, CancellationToken ct) =>
{
    // A {z}/{x}/{y} https template — anything else would just break every street map. https only: the
    // page's CSP allows images from https: (and the page itself is https, so http tiles would be blocked
    // as mixed content anyway).
    if (!request.TileUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || !request.TileUrl.Contains("{z}") || !request.TileUrl.Contains("{x}") || !request.TileUrl.Contains("{y}"))
        return Results.BadRequest(Loc.T("api.theTileUrlNeedsTo"));
    var before = await maps.GetTileSettingsAsync(ct);
    await maps.SaveTileSettingsAsync(request, ctx.User.Identity?.Name, ct);
    await AuditMapAsync(ctx, auditService, "Map.TileSettings", AuditDiff.Build(
        AuditDiff.Of("Tile URL", before.TileUrl, request.TileUrl),
        AuditDiff.Of("Attribution", before.Attribution, request.Attribution)), ct);
    return Results.NoContent();
    // A server-wide setting, and the page's content policy allows images from this server: Settings.Edit too.
}).RequireAuthorization("Cameras.Edit", "Settings.Edit");

// The same heatmap for every camera this viewer can review, combined.
app.MapGet("/api/activity", async (HttpContext ctx, string? range, string? view,
    IActivityService activity, ICameraAccessService cameraAccess, IPermissionService permissions, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (ActivityPeople(ctx) is { Count: > 0 } people)
    {
        if (!(await permissions.GetGrantedAsync(ctx.User, ct)).Has("Faces", "View")) return Results.Forbid();
        return Results.Json(await activity.GetPersonHeatmapAsync(null, accessible, range, view, people, ct));
    }
    var selection = ctx.Request.Query["sel"].Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Take(200).ToList();
    return Results.Json(await activity.GetHeatmapAsync(null, accessible, range, view, selection, ct));
}).RequireAuthorization("Playback.View");

// Speed heatmap (Activity page, Speeds): speed-trap measurements by time of day, for one camera or all
// accessible ones. ?metric= avg|max|over|count; repeated ?trap= ids narrow to those traps.
playbackApi.MapGet("/speed-activity", async (HttpContext ctx, Guid cameraId, string? range, string? view, string? metric,
    IActivityService activity, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);
    var traps = ctx.Request.Query["trap"].Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Take(200).ToList();
    var heatmap = await activity.GetSpeedHeatmapAsync(cameraId, accessible, range, view, metric, traps, ct);
    return heatmap is null ? Results.NotFound() : Results.Json(heatmap);
});

app.MapGet("/api/speed-activity", async (HttpContext ctx, string? range, string? view, string? metric,
    IActivityService activity, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    var traps = ctx.Request.Query["trap"].Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Take(200).ToList();
    return Results.Json(await activity.GetSpeedHeatmapAsync(null, accessible, range, view, metric, traps, ct));
}).RequireAuthorization("Playback.View");

// Recorded push-to-talk presses overlapping a range — Playback plays each in sync with the video and
// marks it on the timeline.
playbackApi.MapGet("/talk-recordings", async (HttpContext ctx, Guid cameraId, DateTime from, DateTime to,
    ITalkRecordingService recordings, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);
    return Results.Json(await recordings.ListAsync(cameraId, from, to, ct));
});

// Footage encryption: master key create / passphrase-protected backup / restore (Settings →
// Encryption). JSON bodies, not forms, so a backup can come back as a file download.
var encryptionApi = app.MapGroup("/api/encryption").RequireAuthorization("Settings.Edit");

encryptionApi.MapPost("/master-key", async (HttpContext ctx, IFootageKeyService keys, IAuditService audit, CancellationToken ct) =>
{
    var before = await keys.GetStatusAsync(ct);
    var status = await keys.CreateMasterKeyAsync(ct);
    if (!before.HasMasterKey)
        await audit.LogAsync("Encryption.MasterKeyCreated", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
            ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), $"Footage master key {status.MasterKeyId} created", ct);
    return Results.Json(status);
});

encryptionApi.MapPost("/backup", async (HttpContext ctx, EncryptionBackupRequest request, IFootageKeyService keys, IAuditService audit, CancellationToken ct) =>
{
    if ((request.Passphrase?.Length ?? 0) < FootageKeyService.MinPassphraseLength)
        return Results.BadRequest(Loc.T("api.useAPassphraseOfAt", new { minPassphraseLength = FootageKeyService.MinPassphraseLength }));
    var json = await keys.ExportBackupAsync(request.Passphrase!, ct);
    if (json is null) return Results.BadRequest(Loc.T("api.thereNoMasterKeyTo"));
    await audit.LogAsync("Encryption.BackupDownloaded", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), "Footage master key backup downloaded", ct);
    return Results.File(System.Text.Encoding.UTF8.GetBytes(json), "application/json", "larisvms-master-key-backup.json");
});

encryptionApi.MapPost("/restore", async (HttpContext ctx, EncryptionRestoreRequest request, IFootageKeyService keys, IAuditService audit, CancellationToken ct) =>
{
    var result = await keys.RestoreBackupAsync(request.Backup ?? "", request.Passphrase ?? "", ct);
    var (ok, message) = result switch
    {
        FootageKeyRestoreResult.Restored => (true, Loc.T("api.masterKeyRestoredEncryptedFootage")),
        FootageKeyRestoreResult.AlreadyInstalled => (true, Loc.T("api.thatTheMasterKeyThis")),
        FootageKeyRestoreResult.WrongPassphrase => (false, Loc.T("api.wrongPassphraseForThisBackup")),
        FootageKeyRestoreResult.DifferentKeyInstalled => (false, Loc.T("api.thisServerAlreadyHasA")),
        _ => (false, Loc.T("api.thatFileIsntALarisvms")),
    };
    if (result == FootageKeyRestoreResult.Restored)
        await audit.LogAsync("Encryption.MasterKeyRestored", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
            ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), "Footage master key restored from a backup", ct);
    return Results.Json(new { ok, message });
});

// Tamper evidence: an export item's signed manifest (download), and this server's public signing
// keys — what the Verify export page checks a manifest's signature against. The keys are public by
// nature; they're behind Exports.View only because nothing outside the app needs to fetch them here
// (Help explains how to verify with openssl from the key inside the manifest).
app.MapGet("/api/exports/items/{id:guid}/manifest", async (HttpContext ctx, Guid id, IExportService exports,
    ICameraAccessService cameraAccess, IPermissionService permissions, ApplicationDbContext db, CancellationToken ct) =>
{
    var access = await LarisVMS.Web.Services.ExportAccess.ForAsync(ctx.User, cameraAccess, permissions, ct);
    if (await access.DownloadForbiddenAsync(db, id, ct) is { } forbidden) return forbidden;
    var json = await exports.GetManifestAsync(id, ct);
    if (json is null) return Results.NotFound();
    return Results.File(System.Text.Encoding.UTF8.GetBytes(json), "application/json", $"export-{id:N}.manifest.json");
}).RequireAuthorization("Exports.View");

app.MapGet("/api/signing-keys", async (ISigningKeyService signing, CancellationToken ct) =>
    Results.Json(await signing.ListPublicKeysAsync(ct))).RequireAuthorization("Exports.View");

// Speed-trap measurements on this camera in a range — Playback's timeline markers and the speed badge
// shown over the video while a measured object is in view.
playbackApi.MapGet("/speeds", async (HttpContext ctx, Guid cameraId, DateTime from, DateTime to,
    ITimelineService timeline, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);
    return Results.Json(await timeline.GetSpeedMarkersAsync(cameraId, from, to, ct));
});

// Playback's "Now": the newest moment that can actually be played (the still-recording segment has no
// row yet, so wall-clock now is almost never playable).
playbackApi.MapGet("/latest-segment-end", async (HttpContext ctx, Guid cameraId,
    ITimelineService timeline, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);
    return Results.Json(new { endUtc = await timeline.GetLatestSegmentEndAsync(cameraId, ct) });
});

// M18: the per-camera timeline's own bookmark markers — same Playback.View gate as the rest of this
// group, no per-camera CameraAccess narrowing (matches Bookmarks/Snapshots' own shared-visibility
// model, see BookmarkService's doc comment). Deliberately left as-is: unlike /timeline and /segments
// above (which hand back actual recording data for one camera), a bookmark is metadata that's
// already visible in full on the shared Bookmarks/Snapshots pages regardless of CameraAccess: this
// route narrowing while those don't would just be an inconsistent partial filter, not a real
// boundary. Revisit only if that shared-visibility model itself changes.
playbackRoutes.Get("/bookmarks", async (Guid cameraId, DateTime from, DateTime to, IBookmarkService bookmarks, CancellationToken ct) =>
    Results.Json(await bookmarks.ListForCameraAsync(cameraId, from, to, ct)))
    .RequireCameraAccess(CameraAccessActions.Playback);

// Merged across the given cameraIds (repeated query param) — the "was anything recording in this
// view" overview timeline on Pages/Playback, separate from the per-camera one above. cameraIds
// omitted falls back to every camera (see GetGlobalBucketsAsync's own doc comment) — playback-
// player.js always passes the current view's own camera set, so in practice this stays scoped to
// what's actually on screen rather than the whole system. Narrowed by CameraAccess regardless of
// what the caller passed: a restricted principal could otherwise still learn "something was
// recording/had motion somewhere" for a camera it can't open, either by omitting cameraIds (the
// documented every-camera fallback) or by naming a disallowed id directly — the merged buckets
// carry no camera identity themselves, but the boolean flags they carry are still a (weak) signal
// about cameras this principal has no access to.
app.MapGet("/api/timeline", async (HttpContext ctx, DateTime from, DateTime to, int? buckets, Guid[]? cameraIds,
    ITimelineService timeline, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    Guid[]? scopedCameraIds;
    if (accessible is null) scopedCameraIds = cameraIds;
    else if (cameraIds is null || cameraIds.Length == 0) scopedCameraIds = accessible.ToArray();
    else scopedCameraIds = cameraIds.Where(accessible.Contains).ToArray();
    return Results.Json(await timeline.GetGlobalBucketsAsync(from, to, buckets ?? 200, scopedCameraIds, ct));
}).RequireAuthorization("Playback.View");

// Audit-only: Pages/Playback resolves which view (and therefore which cameras) is being reviewed
// entirely client-side, so there is no existing server hit that knows "this user just started
// reviewing these cameras" — /playback-segment fires continuously per segment loaded, far too
// granular to be a meaningful audit record. playback-player.js posts here once per view selection —
// the response is ignored client-side, so a failure here can never block playback from starting.
app.MapPost("/api/playback/view-opened", async (HttpContext ctx, ViewOpenedRequest request,
    IViewService viewService, ICameraService cameraService, IAuditService auditService, CancellationToken ct) =>
{
    var userId = ctx.User.ActorId() ?? string.Empty;
    var view = await viewService.GetVisibleToAsync(request.ViewId, userId, ct);
    if (view is null) return Results.NotFound();

    var cameraIds = ViewLayout.CameraIds(view.LayoutJson);
    var cameras = await cameraService.ListAsync(ct);
    var names = cameraIds
        .Select(id => cameras.FirstOrDefault(c => c.Id == id)?.Name ?? id.ToString())
        .ToList();

    await auditService.LogAsync("Playback.View", userId, ctx.User.Identity?.Name,
        ctx.Connection.RemoteIpAddress?.ToString(),
        names.Count == 0
            ? $"View '{view.Name}' (no cameras)"
            : $"View '{view.Name}': {string.Join(", ", names)}",
        ct);
    return Results.NoContent();
}).RequireAuthorization("Playback.View");

// M8: Live-view motion indicator's signal — polled periodically by live-view.js, not pushed. Gated
// Cameras.View (not Playback.View) since it's a Live-page concern, matching /live's own gate.
// Filtered by CameraAccess, same action as /live itself — this returns every camera id with active
// motion system-wide with no per-camera scoping of its own, which let a CameraAccess-restricted
// principal enumerate camera GUIDs (and their live motion state) outside its grants entirely
// through this endpoint, then open them directly via /live.
apiRoutes.Get("/cameras/motion-state", async (HttpContext ctx, ITimelineService timeline,
    ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var ids = await timeline.GetCamerasWithActiveMotionAsync(ct);
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.View, ct);
    if (accessible is not null) ids = ids.Where(accessible.Contains).ToList();
    return Results.Json(ids);
}).RequireAuthorization("Cameras.View");

// Companion to motion-state: which cameras are seeing a *classified* object right now
// (person/vehicle/face) rather than just movement. Separate endpoint rather than a wider
// motion-state payload so the existing badge keeps working untouched on any client that hasn't been
// updated, and so a deployment with no object-capable cameras pays nothing for it. Filtered by
// CameraAccess for the same reason motion-state above now is.
apiRoutes.Get("/cameras/detection-state", async (HttpContext ctx, ITimelineService timeline,
    ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    var states = await timeline.GetActiveDetectionsAsync(ct);
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.View, ct);
    if (accessible is not null) states = states.Where(s => accessible.Contains(s.CameraId)).ToList();
    return Results.Json(states);
}).RequireAuthorization("Cameras.View");

// The admin-configured palette, for the parts of the UI that draw event colors client-side. Only
// motion and recording are needed here: a detected object's color already rides along on each
// timeline bucket (TimelineService resolves it server-side into TagColorHex), so this covers exactly
// the two the canvas would otherwise have to hardcode. Fetched once per page rather than per
// timeline, and timeline.js keeps its built-in fallback so a failure here just means default colors.
app.MapGet("/api/timeline/colors", async (IEventColorService eventColors, CancellationToken ct) =>
{
    var palette = await eventColors.GetAsync(ct);
    return Results.Json(new { motion = palette.MotionColor, recording = palette.RecordingColor });
}).RequireAuthorization("Cameras.View");

// ── Failover plan phase 1: direct-to-node media tickets ──────────────────────────────────────────
// The browser resolves a live ticket before opening its video socket. In proxy mode (the default)
// the ticket just says "carry on connecting to this host's /live" — no behaviour change, and the JS
// falls back to exactly that if this call fails. In direct mode it hands over a wss:// URL straight
// to the node plus a 60s MediaToken, and audits Camera.View here (the node's own /live route, which
// normally logs it, is bypassed). Same RBAC + per-camera narrowing as /live itself.
app.MapGet("/api/media/live-ticket/{cameraId:guid}", async (HttpContext ctx, Guid cameraId,
    ICameraService cameraService, ICameraAccessService cameraAccess, LarisVMS.Web.Services.MediaRoutingService routing,
    IAuditService auditService, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.View, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHaveAccessTo"), statusCode: StatusCodes.Status403Forbidden);

    var camera = await cameraService.GetAsync(cameraId, ct);
    // Failover plan phase 3: live follows the camera to its backup node while its primary is
    // FailedOverAway. The token must be signed with *that* node's key (each node validates against its
    // own MediaSigningKey), and while failed over the stream goes proxy-through-central — the
    // direct/proxy-tier optimisation is pinned to the primary node's config, so it is skipped for the
    // (temporary) failover window rather than routed to a node that may not be in a proxy's list.
    var effectiveNode = await routing.GetEffectiveRecordingNodeAsync(camera, ct);
    if (camera is null || effectiveNode is not { LastIpAddress: not null, LivePort: not null, MediaSigningKey: { } key })
        return Results.Problem(Loc.T("api.thisCameraNodeHasntReported2"),
            statusCode: StatusCodes.Status503ServiceUnavailable);

    var failedOver = effectiveNode.Id != camera.NodeId;
    var route = failedOver
        ? LarisVMS.Web.Services.MediaRoute.Proxy
        : await routing.ResolveAsync(camera.Node, ct);
    if (route.Mode == LarisVMS.Web.Services.MediaStreamMode.Direct)
    {
        await auditService.LogAsync("Camera.View",
            ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
            ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), camera.Name, ct);
        var token = MediaToken.Issue(cameraId, key, TimeSpan.FromSeconds(60));
        return Results.Json(new MediaLiveTicket("direct", route.Insecure,
            $"wss://{route.DirectHost}:{route.DirectPort}/live/{cameraId}",
            route.Insecure ? $"https://{route.DirectHost}:{route.DirectPort}/" : null,
            token, 60));
    }

    return Results.Json(new MediaLiveTicket("proxy", false, $"/live/{cameraId}", null, null, 0));
}).RequireAuthorization("Cameras.View");

// Live video as one continuous fragmented MP4 over plain HTTP, for programs that can't open this
// app's WebSocket: Home Assistant's Generic Camera (its stream source is ffmpeg), ffmpeg, and VLC. It
// reads the same node fanout /live does, so the camera isn't asked for a second stream, and privacy
// masks apply the same way. Live.Stream is granted to no role by default (opt-in), and the per-camera
// View narrowing and the minute-by-minute recheck are the same as /live's.
app.MapGet("/api/v1/cameras/{cameraId:guid}/stream.mp4", async (HttpContext ctx, Guid cameraId, ICameraService cameraService,
    ICameraAccessService cameraAccess, IAuditService auditService, LarisVMS.Web.Services.MediaRelayMetrics relayMetrics,
    LarisVMS.Web.Services.MediaRoutingService routing, CancellationToken ct, string? quality = null) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.View, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHaveAccessTo"), statusCode: StatusCodes.Status403Forbidden);

    var camera = await cameraService.GetAsync(cameraId, ct);
    if (camera is null) return Results.NotFound();
    var effNode = await routing.GetEffectiveRecordingNodeAsync(camera, ct);
    if (effNode is not { LastIpAddress: { } ip, LivePort: { } port, MediaSigningKey: { } key })
        return Results.Problem(Loc.T("api.nodeNotLiveReadyDetail"), statusCode: StatusCodes.Status503ServiceUnavailable);

    var token = MediaToken.Issue(cameraId, key, TimeSpan.FromSeconds(60));
    var roleQuery = string.Equals(quality, "sub", StringComparison.OrdinalIgnoreCase) ? "&role=sub" : "";
    var nodeUri = NodeTlsTargets.Shared.Rewrite(new Uri($"ws://{ip}:{port}/live/{cameraId}?token={Uri.EscapeDataString(token)}{roleQuery}"));
    using var nodeSocket = new ClientWebSocket();
    nodeSocket.Options.RemoteCertificateValidationCallback = NodeTlsTargets.Shared.Check;
    nodeSocket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
    nodeSocket.Options.SetRequestHeader(MediaToken.RelayHeader,
        MediaToken.IssueFor(MediaToken.Purposes.Relay, cameraId, key, TimeSpan.FromSeconds(60)));
    try
    {
        await nodeSocket.ConnectAsync(nodeUri, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(NodeUnreachable(ctx, ex), statusCode: StatusCodes.Status502BadGateway);
    }

    await auditService.LogAsync("Camera.View", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), camera.Name + " (stream.mp4)", ct);

    ctx.Response.ContentType = "video/mp4";
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
    relayMetrics.EnterLiveRelay();
    try
    {
        using var stillAllowed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = RecheckLiveAccessAsync(ctx, cameraId, CameraAccessActions.View, stillAllowed);
        await LarisVMS.Web.Services.LiveHttpRelay.CopyAsync(nodeSocket, ctx.Response.Body, stillAllowed.Token);
    }
    finally
    {
        relayMetrics.ExitLiveRelay();
    }
    return Results.Empty;
}).RequireAuthorization("Live.Stream");

// Client time-to-first-frame beacon for the direct-vs-proxy A/B — logged, not stored.
app.MapPost("/api/media/timing", (MediaTimingBeacon beacon, ILoggerFactory loggerFactory) =>
{
    // Mode comes from the browser: only the two known values reach the log, so a crafted one can't
    // forge log lines.
    var mode = beacon.Mode is "direct" or "proxy" ? beacon.Mode : "other";
    loggerFactory.CreateLogger("MediaTiming").LogInformation(
        "time-to-first-frame camera={CameraId} mode={Mode} ms={Ms:F0}", beacon.CameraId, mode, beacon.MsToFirstFrame);
    return Results.NoContent();
}).RequireAuthorization("Cameras.View");

// Live-view stutter/catch-up investigation: turns live-view.js's console-only drift-controller
// events (catchup, hard_resync, gap_jump, server_disconnect) into a queryable log record, so
// whether these are the expected occasional rate-trim or a real capacity/network problem can be
// judged from logs instead of needing a browser open with devtools at the right moment.
app.MapPost("/api/media/stream-event", (MediaStreamEventBeacon beacon, ILoggerFactory loggerFactory) =>
{
    loggerFactory.CreateLogger("MediaStreamHealth").LogInformation(
        "stream event camera={CameraId} role={Role} mode={StreamMode} type={EventType} magnitude={Magnitude} detail={Detail}",
        beacon.CameraId, LogSafe(beacon.Role), LogSafe(beacon.StreamMode), LogSafe(beacon.EventType), beacon.Magnitude, LogSafe(beacon.Detail));
    return Results.NoContent();
}).RequireAuthorization("Cameras.View");

// M11: Pages/Index's own 60s AJAX refresh (dashboard.js) — same IDashboardService.GetHealthAsync
// Pages/Index.cshtml.cs's OnGetAsync itself calls, so the polled data and the server-rendered
// initial page can never independently drift out of sync. Needs Dashboard.View, like the page's
// widgets (the page itself only shows a welcome note without it).
app.MapGet("/api/dashboard", async (HttpContext ctx, IDashboardService dashboardService, CancellationToken ct) =>
    Results.Json(await dashboardService.GetHealthAsync(ctx.User, ct))
).RequireAuthorization("Dashboard.View");

// Configurable dashboard widgets. Each `w` is "key" or "key|option|option", where an option is a
// look-back window (1h/24h/7d/30d), "asc" for lowest-first, or "k=a,b" for latest-detections' types
// — e.g. ?w=cam-fps|asc&w=cam-human|7d&w=latest-detections|k=Human,Motion.
// One call per 60s poll returns the top 10 of every list widget on the user's dashboard.
app.MapGet("/api/dashboard/widgets", async (HttpContext ctx, IDashboardWidgetService widgets,
    IAuthorizationService authz, CancellationToken ct) =>
{
    var viewer = await DashboardViewerFor(ctx.User, authz);
    var requested = ctx.Request.Query["w"]
        .Where(w => !string.IsNullOrWhiteSpace(w))
        .Take(64)
        .Select(w => DashboardWidgetCatalog.ParseSpec(w!))
        .ToList();
    return Results.Json(new { results = await widgets.GetTopAsync(viewer, requested, ct) });
}).RequireAuthorization("Dashboard.View");

// The full report behind a widget's title: every row, filterable, 100 per page.
app.MapGet("/api/dashboard/widgets/{key}/report", async (string key, HttpContext ctx, IDashboardWidgetService widgets,
    IAuthorizationService authz, int? page, int? pageSize, string? q, Guid? nodeId, string? sort, string? dir,
    string? window, bool? asc, string? kinds, CancellationToken ct) =>
{
    var viewer = await DashboardViewerFor(ctx.User, authz);
    var options = new DashboardWidgetOptions(window, asc ?? false,
        kinds is null ? null : DashboardWidgetCatalog.ParseKinds(kinds));
    var report = await widgets.GetReportAsync(viewer, key, options,
        page ?? 1, pageSize ?? DashboardWidgetService.MaxReportPageSize, q, nodeId, sort, dir == "desc", ct);
    return report is null ? Results.NotFound() : Results.Json(report);
}).RequireAuthorization("Dashboard.View");

static async Task<DashboardViewer> DashboardViewerFor(System.Security.Claims.ClaimsPrincipal user, IAuthorizationService authz) =>
    new(user,
        CanViewAlerts: (await authz.AuthorizeAsync(user, "Alerts.Edit")).Succeeded,
        CanOpenNodes: (await authz.AuthorizeAsync(user, "Nodes.Edit")).Succeeded);

// ── REST API (M20 pass 1) ────────────────────────────────────────────────────
// Authenticated by ApiKeyAuthMiddleware above via the "X-Api-Key" header (or, since that middleware
// only ever *adds* a principal and never removes one, an admin's own cookie session also reaches this
// the same as any other [Authorize]'d page). Gated on Dashboard.View — already in PermissionCatalog,
// already seeded onto the built-in "API/Integration" role, unused anywhere else in the app until now.
// Cameras are scoped through CameraAccess exactly like Pages/Index and GET /api/dashboard already are
// (GetHealthAsync is reused unmodified) — a key bound to a camera-restricted role sees only what that
// role can see. Node storage has no such per-node ACL anywhere in this app, so it's a flat list of
// every node (GetAllNodeStatusAsync), not narrowed the way GetHealthAsync's own node tally is.
app.MapGet("/api/v1/status", async (HttpContext ctx, IDashboardService dashboardService, CancellationToken ct) =>
{
    var health = await dashboardService.GetHealthAsync(ctx.User, ct);
    var nodes = await dashboardService.GetAllNodeStatusAsync(ct);
    return Results.Json(new { cameras = health.Rows, nodes });
}).RequireAuthorization("Dashboard.View");

app.MapManualRecordingApi();
app.MapViewTreeApi();

// ── User preferences (M14) ───────────────────────────────────────────────────
// The server-backed replacement for what used to live only in localStorage — theme, last-watched
// view, table page size, playback clock format. Plain [Authorize] (no specific resource policy):
// every signed-in user reads and writes only their own preferences, identified from their own
// claims, never someone else's — there's nothing here for a permission to scope.
app.MapGet("/api/preferences", async (HttpContext ctx, IUserPreferenceService preferences, CancellationToken ct) =>
{
    var userId = ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
    if (userId is null) return Results.Unauthorized();
    return Results.Json(await preferences.GetAllAsync(userId, ct));
}).RequireAuthorization();

app.MapPut("/api/preferences/{key}", async (string key, HttpContext ctx, SetPreferenceRequest request,
    IUserPreferenceService preferences, CancellationToken ct) =>
{
    var userId = ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
    if (userId is null) return Results.Unauthorized();
    // Generous for real use (dashboard layouts, column choices), bounded for anything else.
    if (key.Length > 250 || (request.Value?.Length ?? 0) > 256 * 1024) return Results.BadRequest(Loc.T("api.thatPreferenceIsTooLarge"));
    var existing = await preferences.GetAllAsync(userId, ct);
    if (!existing.ContainsKey(key) && existing.Count >= 500) return Results.BadRequest(Loc.T("api.tooManySavedPreferences"));
    await preferences.SetAsync(userId, key, request.Value ?? "", ct);
    return Results.NoContent();
}).RequireAuthorization();

// ── Content-Security-Policy reports ──────────────────────────────────────────
// Browsers post here when the strict script policy blocks (or, while report-only, would block)
// something. Both report formats: "application/csp-report" ({"csp-report": {...}}) and the
// Reporting API's "application/reports+json" ([{ "body": {...} }]). Anonymous (a report can arrive
// from the sign-in page), small, rate-limited, and only summarized into memory and the log.
app.MapPost("/api/csp-report", async (HttpContext ctx, LarisVMS.Web.Security.CspReports reports, ILoggerFactory loggerFactory) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var buffer = new char[16 * 1024];
    var read = await reader.ReadBlockAsync(buffer, ctx.RequestAborted);
    try
    {
        using var doc = System.Text.Json.JsonDocument.Parse(new string(buffer, 0, read));
        IEnumerable<System.Text.Json.JsonElement> bodies;
        if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            bodies = doc.RootElement.EnumerateArray().Select(r => r.TryGetProperty("body", out var b) ? b : r).ToList();
        else
            bodies = [doc.RootElement.TryGetProperty("csp-report", out var legacy) ? legacy : doc.RootElement];
        foreach (var body in bodies.Take(10))
        {
            string Field(params string[] names) => names.Select(n => body.TryGetProperty(n, out var v) ? v.ToString() : null)
                .FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";
            var entry = new LarisVMS.Web.Security.CspReports.Entry(DateTime.UtcNow,
                LogSafe(Field("effectiveDirective", "effective-directive", "violated-directive")) ?? "",
                LogSafe(Field("blockedURL", "blocked-uri")) ?? "",
                LogSafe($"{Field("documentURL", "document-uri")} {Field("sourceFile", "source-file")}:{Field("lineNumber", "line-number")}") ?? "");
            reports.Add(entry);
            loggerFactory.CreateLogger("Csp").LogWarning("CSP violation: {Directive} blocked {Blocked} at {Source}", entry.Directive, entry.Blocked, entry.Source);
        }
    }
    catch (System.Text.Json.JsonException) { /* not a report */ }
    return Results.NoContent();
}).AllowAnonymous().RequireRateLimiting("csp-report").WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024));

// ── Session heartbeat ────────────────────────────────────────────────────────
// Live view polls this so a disabled user's direct-to-node streams stop: those sockets go straight to
// the node, so nothing on this tier can close them. Anonymous-allowed so a rejected cookie gets a
// plain 401 instead of the cookie handler's 302 to the login page.
app.MapGet("/api/session/ping", (HttpContext ctx) =>
    ctx.User.Identity?.IsAuthenticated == true ? Results.NoContent() : Results.Unauthorized())
    .AllowAnonymous();

// ── Active Directory group lookup ────────────────────────────────────────────
// Backs the group autocomplete on Settings › Active Directory: up to 10 security groups whose name
// starts with q, alphabetical. Works once a domain is saved, before AD sign-in is switched on, so
// groups can be linked first.
app.MapGet("/api/admin/ad/groups", async (string? q, ApplicationDbContext db, IActiveDirectoryService directory,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(q)) return Results.Json(Array.Empty<object>());
    var settings = await db.ActiveDirectorySettings.AsNoTracking().FirstOrDefaultAsync(ct);
    if (settings is null || !AdDomain.IsValid(settings.Domain))
        return Results.Problem(Loc.T("api.saveAnActiveDirectoryDomain"), statusCode: StatusCodes.Status409Conflict);
    try
    {
        var groups = await directory.SearchGroupsAsync(settings, q, 10, ct);
        return Results.Json(groups.Select(g => new { name = g.Name, sid = g.Sid }));
    }
    catch (ActiveDirectoryException ex)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
    }
}).RequireAuthorization("Settings.Edit");

// ── Audit log CSV export (Phase 2 Blazor migration) ──────────────────────────
// Ported from AuditLogsModel.OnGetExportAsync (Pages/Logs/AuditLogs.cshtml.cs) when that page moved
// to Components/Pages/Logs/AuditLogs.razor — Razor Pages' second-GET-handler convention
// (?handler=Export) has no Blazor equivalent, so this became a real minimal-API endpoint instead of
// a mechanical port. Both policies required (AND, via the params-array overload), matching the old
// page's combined check: [Authorize("Logs.View")] on the page itself, plus an inline Logs.Export
// check inside the handler.
app.MapGet("/api/logs/audit/export", async (HttpContext ctx, string? q, string? actor, string? from, string? to,
    ApplicationDbContext db, IAuditService audit, CancellationToken ct) =>
{
    var query = db.AuditLogs.AsNoTracking().AsQueryable();

    if (!string.IsNullOrWhiteSpace(q))
        query = query.Where(l => l.Action.Contains(q) || (l.Details != null && l.Details.Contains(q)));

    if (!string.IsNullOrWhiteSpace(actor))
        query = query.Where(l => l.UserName != null && l.UserName.Contains(actor));

    // OccurredAt is UTC, while from/to come from a date picker that means a *local* day — see
    // LocalDateFilter for the offset bug this fixes.
    if (LocalDateFilter.StartOfDayUtc(from) is { } fromUtc)
        query = query.Where(l => l.OccurredAt >= fromUtc);
    if (LocalDateFilter.EndOfDayUtc(to) is { } toUtc)
        query = query.Where(l => l.OccurredAt <= toUtc);

    // Taking a copy of the audit log is itself recorded.
    var count = await query.CountAsync(ct);
    await audit.LogAsync("AuditLog.Exported", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(),
        $"{count} entries (search: {q ?? "-"}, user: {actor ?? "-"}, from: {from ?? "-"}, to: {to ?? "-"})", ct);

    // A leading = + - @ (or tab/CR) makes Excel run the cell as a formula; a ' in front shows it as text.
    static string CsvField(string? value)
    {
        value ??= string.Empty;
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    // Written row by row as it's read, so a large audit log never sits in memory whole.
    return Results.Stream(async body =>
    {
        await using var writer = new StreamWriter(body, new UTF8Encoding(false));
        await writer.WriteAsync("Time (UTC),Action,User,IP Address,Details\n");
        await foreach (var log in query.OrderByDescending(l => l.OccurredAt).AsAsyncEnumerable().WithCancellation(ct))
        {
            await writer.WriteAsync(new StringBuilder()
                .Append(CsvField(log.OccurredAt.ToString("O"))).Append(',')
                .Append(CsvField(log.Action)).Append(',')
                .Append(CsvField(log.UserName)).Append(',')
                .Append(CsvField(log.IpAddress)).Append(',')
                .Append(CsvField(log.Details)).Append('\n'));
        }
    }, "text/csv", $"audit-log-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv");
}).RequireAuthorization("Logs.View", "Logs.Export");

app.MapGet("/playback-segment/{cameraId:guid}/{segmentId:long}", async (
    HttpContext ctx, Guid cameraId, long segmentId, ITimelineService timeline, ICameraAccessService cameraAccess,
    IHttpClientFactory httpFactory, LarisVMS.Web.Services.MediaRoutingService routing,
    LarisVMS.Web.Services.MediaRelayMetrics relayMetrics, CancellationToken ct) =>
{
    // The group's Playback.View gate says this principal can review *some* camera's footage —
    // CameraAccess narrows it to *this* camera — this is the endpoint that actually streams the
    // video bytes, previously reachable for any cameraId once the global gate was met. Same fix as
    // /live's own (see that endpoint's own comment).
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);

    var segment = await timeline.GetSegmentForPlaybackAsync(cameraId, segmentId, ct);
    if (segment is null) return Results.NotFound();
    if (segment.NodeIp is null || segment.NodeLivePort is null || segment.NodeMediaSigningKey is null)
    {
        return Results.Problem(
            Loc.T("api.thisSegmentNodeHasntReported"),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    // M18 follow-up: forwarded as-is, not validated against anything here — same "not part of the
    // token, it only picks where inside an already-authorized file to start" reasoning as /live's own
    // ?role=. The node ignores it entirely (falls back to the whole file) below its own threshold or
    // once no usable fragment index exists, so there's nothing for this tier to double-check.
    var seekSecondsQuery = ctx.Request.Query["seekSeconds"].ToString();
    var seekSecondsPart = string.IsNullOrEmpty(seekSecondsQuery) ? "" : $"&seekSeconds={Uri.EscapeDataString(seekSecondsQuery)}";

    // Failover plan phase 1: direct mode — 302 the browser straight to the node over HTTPS. fetch()
    // follows the redirect, so playback-player.js needs no change at all; the node sends the CORS
    // headers the cross-origin read needs (and exposes X-Fragment-Start-Seconds). A fresh
    // IssueForSegment token per request, exactly as the proxy path mints below — the node's phase-5c
    // replay cache then makes each one single-use.
    // ?relay=1: the browser couldn't reach the node itself (playback-player.js), so it's relayed.
    var route = ctx.Request.Query["relay"] == "1"
        ? LarisVMS.Web.Services.MediaRoute.Proxy
        : await routing.ResolveByNodeIdAsync(segment.NodeId, ct);
    if (route.Mode == LarisVMS.Web.Services.MediaStreamMode.Direct)
    {
        var directToken = MediaToken.IssueForSegment(cameraId, segment.FilePath, segment.NodeMediaSigningKey, TimeSpan.FromSeconds(30));
        return Results.Redirect(
            $"https://{route.DirectHost}:{route.DirectPort}/playback-segment/{cameraId}" +
            $"?path={Uri.EscapeDataString(segment.FilePath)}&token={Uri.EscapeDataString(directToken)}{seekSecondsPart}");
    }

    var token = MediaToken.IssueForSegment(cameraId, segment.FilePath, segment.NodeMediaSigningKey, TimeSpan.FromSeconds(30));
    var nodeUri = $"http://{segment.NodeIp}:{segment.NodeLivePort}/playback-segment/{cameraId}" +
        $"?path={Uri.EscapeDataString(segment.FilePath)}&token={Uri.EscapeDataString(token)}{seekSecondsPart}";

    // Shorter than HttpClient's 100s default — a genuinely stuck node/storage read (confirmed
    // possible: a slow SMB share) shouldn't be able to hold this request open for nearly two
    // minutes with the browser just showing "Loading…" the whole time.
    var client = httpFactory.CreateClient(LarisVMS.Core.Security.NodeTlsTargets.HttpClientName);
    client.Timeout = TimeSpan.FromSeconds(25);
    HttpResponseMessage nodeResponse;
    try
    {
        // See MediaTokenRequest's own doc comment: also sent as ?token= above for a node that
        // hasn't updated yet.
        nodeResponse = await client.SendAsync(MediaTokenRequest.Create(HttpMethod.Get, nodeUri, token),
            HttpCompletionOption.ResponseHeadersRead, ct);
    }
    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Problem(Loc.T("api.timedOutWaitingForThe2"),
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(NodeUnreachable(ctx, ex), statusCode: StatusCodes.Status502BadGateway);
    }

    if (!nodeResponse.IsSuccessStatusCode)
    {
        return Results.StatusCode((int)nodeResponse.StatusCode);
    }

    // Present only when the node actually served a partial (fragment-aligned) response — absent for
    // the ordinary whole-file case, which the client already treats as "started at true segment
    // start" without needing to be told so explicitly.
    if (nodeResponse.Headers.TryGetValues("X-Fragment-Start-Seconds", out var fragmentStartValues))
    {
        ctx.Response.Headers["X-Fragment-Start-Seconds"] = fragmentStartValues.FirstOrDefault();
    }

    // Failover plan phase 1: count what's still being relayed through this tier for the A/B.
    relayMetrics.RecordPlaybackProxied(nodeResponse.Content.Headers.ContentLength ?? 0);

    return Results.Stream(await nodeResponse.Content.ReadAsStreamAsync(ct), "video/mp4");
}).RequireAuthorization("Playback.View");

// One recorded push-to-talk press's WAV, proxied from its node like /playback-segment (always
// proxied — the files are small). Range requests pass through so the <audio> element can seek.
app.MapGet("/talk-audio/{cameraId:guid}/{recordingId:long}", async (HttpContext ctx, Guid cameraId, long recordingId,
    ITalkRecordingService recordings, INodeService nodeService, ICameraAccessService cameraAccess,
    IHttpClientFactory httpFactory, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    var recording = await recordings.GetAsync(recordingId, ct);
    if (recording is null || recording.CameraId != cameraId)
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    var node = (await nodeService.ListAsync(ct)).FirstOrDefault(n => n.Id == recording.NodeId);
    if (node is not { LastIpAddress: { } ip, LivePort: { } port, MediaSigningKey: { } key })
    {
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return;
    }

    var token = MediaToken.IssueForSegment(cameraId, recording.FilePath, key, TimeSpan.FromSeconds(30));
    var nodeUri = $"http://{ip}:{port}/talk-audio/{cameraId}?path={Uri.EscapeDataString(recording.FilePath)}&token={Uri.EscapeDataString(token)}";
    using var request = MediaTokenRequest.Create(HttpMethod.Get, nodeUri, token);
    if (ctx.Request.Headers.Range.Count > 0) request.Headers.TryAddWithoutValidation("Range", ctx.Request.Headers.Range.ToString());

    var client = httpFactory.CreateClient(LarisVMS.Core.Security.NodeTlsTargets.HttpClientName);
    client.Timeout = TimeSpan.FromSeconds(25);
    HttpResponseMessage nodeResponse;
    try
    {
        nodeResponse = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
    {
        ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
        return;
    }
    using (nodeResponse)
    {
        ctx.Response.StatusCode = (int)nodeResponse.StatusCode;
        if (!nodeResponse.IsSuccessStatusCode) return;
        ctx.Response.Headers.AcceptRanges = "bytes";
        if (nodeResponse.Content.Headers.ContentRange is { } range) ctx.Response.Headers.ContentRange = range.ToString();
        if (nodeResponse.Content.Headers.ContentLength is { } length) ctx.Response.ContentLength = length;
        ctx.Response.ContentType = "audio/wav";
        await using var body = await nodeResponse.Content.ReadAsStreamAsync(ct);
        await body.CopyToAsync(ctx.Response.Body, ct);
    }
}).RequireAuthorization("Playback.View");

// M7 pass 2: same "browser never talks to a node directly" proxy shape as /playback-segment above,
// but for one extracted JPEG hover-preview frame instead of a whole segment's bytes. Shared by both
// the bucketed/historical lookup (atUtc-based) below and the Dashboard's "most recent" lookup —
// everything past resolving a ThumbnailInfo is identical proxy plumbing (token, node URI, relay).
// 150 mirrors LarisVMS.Media.ThumbnailCapture.DefaultMaxDimension — duplicated as a literal rather
// than referenced, since LarisVMS.Web has no project reference to LarisVMS.Media (it never runs
// ffmpeg itself, only proxies to a node that does) and taking one on just for this constant isn't
// worth the coupling.
static async Task<IResult> ProxyThumbnailAsync(Guid cameraId, ThumbnailInfo? thumb, IHttpClientFactory httpFactory, CancellationToken ct, HttpContext httpContext, bool longLivedCache, int maxDimension = 150, int quality = 8)
{
    if (thumb is null) return Results.NotFound();
    if (thumb.NodeIp is null || thumb.NodeLivePort is null || thumb.NodeMediaSigningKey is null)
    {
        return Results.Problem(
            Loc.T("api.thisSegmentNodeHasntReported"),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    // Shorter than /playback-segment's 25s — this relays one small JPEG frame, not a video segment.
    var client = httpFactory.CreateClient(LarisVMS.Core.Security.NodeTlsTargets.HttpClientName);
    client.Timeout = TimeSpan.FromSeconds(15);

    Task<HttpResponseMessage> RequestAsync(int offsetSeconds)
    {
        var token = MediaToken.IssueForThumbnail(cameraId, thumb.FilePath, offsetSeconds, thumb.NodeMediaSigningKey, TimeSpan.FromSeconds(30));
        var nodeUri = $"http://{thumb.NodeIp}:{thumb.NodeLivePort}/playback-thumbnail/{cameraId}" +
            $"?path={Uri.EscapeDataString(thumb.FilePath)}&offset={offsetSeconds}&token={Uri.EscapeDataString(token)}&maxDim={maxDimension}&q={quality}";
        // See MediaTokenRequest's own doc comment: also sent as ?token= above for a node that
        // hasn't updated yet.
        return client.SendAsync(MediaTokenRequest.Create(HttpMethod.Get, nodeUri, token), HttpCompletionOption.ResponseHeadersRead, ct);
    }

    HttpResponseMessage nodeResponse;
    try
    {
        nodeResponse = await RequestAsync(thumb.OffsetSeconds);

        // Segment.DurationMs is derived from wall-clock EndUtc-StartUtc (NodeService.RecordSegmentsAsync),
        // not a re-measurement of the file's actual encoded duration — the two can drift by a second or
        // so, and GetExactThumbnailInfoAsync's offset (unlike the bucketed lookup's near-universal 0,
        // always safe since any valid segment file has content at its own start) routinely targets
        // right up against that clamp, close to the segment's believed end. ffmpeg's -ss there is
        // unclamped against the *real* file (ThumbnailCapture.cs), so a small mismatch makes it seek
        // past actual content and the node correctly reports that as 502 rather than hanging — confirmed
        // live as soon as the exact-offset lookup shipped. Retrying once at offset 0 on the very same
        // segment/file trades exact-instant precision for a guaranteed hit, only on this already-failed
        // path — cheaper and more robust than trying to predict how much clamp margin is "enough".
        if (nodeResponse.StatusCode == (System.Net.HttpStatusCode)StatusCodes.Status502BadGateway && thumb.OffsetSeconds != 0)
        {
            nodeResponse.Dispose();
            nodeResponse = await RequestAsync(0);
        }
    }
    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Problem(Loc.T("api.timedOutWaitingForThe2"),
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(NodeUnreachable(httpContext, ex), statusCode: StatusCodes.Status502BadGateway);
    }

    if (!nodeResponse.IsSuccessStatusCode)
    {
        return Results.StatusCode((int)nodeResponse.StatusCode);
    }

    // longLivedCache is false only for the "latest" lookup (Dashboard) — that one's whole point is
    // showing whatever's newest, so caching it would just freeze the dashboard on the first frame it
    // ever saw. Every atUtc-based lookup (hover-preview and Snapshots' exact cards alike) targets a
    // specific already-recorded instant, so the browser can skip the network on most repeat views
    // rather than re-fetching bytes it already has — confirmed live as the real cost behind Snapshots
    // feeling uncached even though the node's own on-disk cache was already being hit: every reload
    // still paid a full round trip per card.
    //
    // Deliberately NOT `immutable`/a year-long max-age, even though the underlying footage itself
    // never changes: the *extraction* can — this exact deployment already has one real example, a
    // batch of pre-M18 cache files on disk with a different naming scheme than this code now expects
    // (no `_{maxDim}q{quality}` suffix), proof the node-side generation logic has changed under
    // already-served URLs before and could again (a future quality/crop fix, say). A day-scale
    // max-age cuts the network round trip for the case this exists to fix (reloading the same page
    // again shortly after) while any such change still self-heals within a bounded window, with no
    // manual cache-busting scheme needed. `private`, not `public` — this is an authenticated,
    // per-user-permissioned resource (RequireAuthorization below), not something a shared/intermediary
    // cache should ever store.
    if (longLivedCache) httpContext.Response.Headers.CacheControl = "private, max-age=86400";

    // Pass the node's own Content-Type through (image/webp for new cache files, image/jpeg for
    // legacy ones) rather than asserting one — both are served from the same routes now.
    return Results.Stream(await nodeResponse.Content.ReadAsStreamAsync(ct),
        nodeResponse.Content.Headers.ContentType?.ToString() ?? "image/jpeg");
}

// GetThumbnailInfoAsync resolves which segment covers atUtc and buckets/clamps the offset within it
// server-side. exact=true (M18: Pages/Snapshots) skips the 5-minute bucketing and resolves the exact
// requested instant instead — see GetExactThumbnailInfoAsync's own doc comment for why the hover-scrub
// caller above can't just always do this. `exact = false` (a real C# default, not just bool's usual
// zero-value) is required, not cosmetic: a minimal-API primitive parameter with no default is treated
// as a *required* query-string value, and every caller but Snapshots omits `exact` entirely — without
// this default the framework rejected every one of those (the hover-preview path that predates this
// parameter) outright with 400 Bad Request. Confirmed live: every hover-thumbnail request broke the
// moment this parameter was added without one.
app.MapGet("/playback-thumbnail/{cameraId:guid}", async (
    Guid cameraId, DateTime atUtc, ITimelineService timeline, ICameraAccessService cameraAccess,
    IHttpClientFactory httpFactory, CancellationToken ct, HttpContext httpContext, bool exact = false) =>
{
    // Narrowed by CameraAccess same as /playback-segment and the playbackApi group — this is the
    // Snapshots-card and hover-scrub lookup, and previously relied on the group's global
    // Playback.View gate alone with no per-camera check of its own.
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(httpContext.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);

    return await ProxyThumbnailAsync(cameraId,
        exact ? await timeline.GetExactThumbnailInfoAsync(cameraId, atUtc, ct) : await timeline.GetThumbnailInfoAsync(cameraId, atUtc, ct),
        httpFactory, ct, httpContext, longLivedCache: true,
        // exact is Snapshots' own card thumbnails — something a viewer actually looks closely at, not
        // a fleeting scrub-hover preview, so it gets a genuinely detailed frame. The cap is on the
        // *longer* edge (scale=N:N:force_original_aspect_ratio=decrease), so on a 16:9 source 1280
        // yields 1280x720 — the requested 720 vertical. An earlier 854 was the same arithmetic aimed
        // at 480 vertical, which was reported as still too low to make out what's in a frame. Every
        // common ratio clears the 480-vertical floor at this cap (4:3 -> 960, 1:1 -> 1280, portrait
        // -> 1280); only genuinely ultrawide sources (21:9 -> 549, 2.39:1 -> 536) land between 480
        // and 720, which is inherent to the shape rather than something a bigger cap would fix.
        //
        // -q:v also eases from 8 to 4: at 150px nobody reads detail out of a hover preview so heavy
        // compression is free there, but at 1280px JPEG artifacts were themselves part of "hard to
        // make out" — resolution alone wouldn't have fixed it.
        maxDimension: exact ? 1280 : 150,
        quality: exact ? 4 : 8);
}).RequireAuthorization("Playback.View");

// Dashboard's "most recent thumbnail" column (Pages/Index, dashboard.js) — plain [Authorize], not
// Playback.View, matching Pages/Index's own gate (IndexModel has no specific resource policy) rather
// than the stricter one the historical/scrub lookup above uses. Still narrowed by CameraAccess
// (View, matching the Dashboard's own per-row filtering in DashboardService) even though the group
// gate stays plain-authenticated: this is per-camera hiding, not a new RBAC requirement, so a
// restricted camera stays hidden even if this endpoint is hit directly rather than only through a
// Dashboard row that was already filtered out.
var latestThumbnail = async (
    Guid cameraId, ITimelineService timeline, ICameraAccessService cameraAccess,
    IHttpClientFactory httpFactory, CancellationToken ct, HttpContext httpContext) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(httpContext.User, CameraAccessActions.View, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHaveAccessTo"), statusCode: StatusCodes.Status403Forbidden);

    return await ProxyThumbnailAsync(cameraId, await timeline.GetLatestThumbnailInfoAsync(cameraId, ct), httpFactory, ct, httpContext, longLivedCache: false);
};
app.MapGet("/playback-thumbnail/{cameraId:guid}/latest", latestThumbnail).RequireAuthorization();
// A named permission, unlike the route above: a key's limits only apply to routes that check one.
app.MapGet("/api/v1/cameras/{cameraId:guid}/thumbnail/latest", latestThumbnail).RequireAuthorization("Cameras.View");

// Object detection plan decision 10: same "browser never talks to a node directly" proxy shape as
// ProxyThumbnailAsync above, but for one AI-detection span's cropped best-frame image instead of a
// plain frame at a given instant — see GetSnapshotImageInfoAsync's own doc comment for how the
// underlying segment/offset/box get resolved.
async Task<IResult> ProxySnapshotImageAsync(Guid cameraId, SnapshotImageInfo? info, IHttpClientFactory httpFactory, CancellationToken ct, HttpContext httpContext)
{
    if (info is null) return Results.NotFound();
    if (info.NodeIp is null || info.NodeLivePort is null || info.NodeMediaSigningKey is null)
    {
        return Results.Problem(
            Loc.T("api.thisSegmentNodeHasntReported"),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var client = httpFactory.CreateClient(LarisVMS.Core.Security.NodeTlsTargets.HttpClientName);
    client.Timeout = TimeSpan.FromSeconds(15);

    // Reuses the existing hover-thumbnail token (cameraId+filePath+offsetSeconds) — see the node-side
    // route's own doc comment for why that's the right security boundary here too. The box/frame
    // dimensions ride unsigned, same "quality knob, not tamper-sensitive" reasoning maxDim/q already
    // use on the thumbnail proxy.
    Task<HttpResponseMessage> RequestAsync(int offsetSeconds, long offsetMs, long bestFrameTicks) =>
        client.SendAsync(SnapshotImageRequest.Create(cameraId, info, offsetSeconds, offsetMs, bestFrameTicks),
            HttpCompletionOption.ResponseHeadersRead, ct);

    HttpResponseMessage nodeResponse;
    try
    {
        nodeResponse = await RequestAsync(info.OffsetSeconds, info.OffsetMs, info.BestFrameTicksUtc);

        // Same drift ProxyThumbnailAsync's own identical retry already documents: Segment.DurationMs
        // is wall-clock derived (NodeService.RecordSegmentsAsync), not a re-measurement of the file's
        // actual encoded duration, and GetSnapshotImageInfoAsync's offset is clamped against that
        // same possibly-inflated value — so it can still land past the real content, especially for a
        // best-frame instant near a short/truncated segment's believed end. Confirmed live: two
        // AI-detection spans 502'd on every load, offset unclamped against the real file each time,
        // while every other span on the same page succeeded. Retrying once at offset 0 on the same
        // segment/box trades exact-instant precision for a guaranteed hit, only on this already-failed
        // path — the box coordinates are unaffected, so the crop position is still correct, just from
        // an earlier frame in the same recording.
        if (nodeResponse.StatusCode == (System.Net.HttpStatusCode)StatusCodes.Status502BadGateway && info.OffsetSeconds != 0)
        {
            nodeResponse.Dispose();
            // Retry from the segment's start; keep bestFrameTicks so a pre-cropped eager snapshot is
            // still preferred (it doesn't depend on the segment seek at all).
            nodeResponse = await RequestAsync(0, 0, info.BestFrameTicksUtc);

            // No longer silent: this substitutes the segment's FIRST frame for the detection instant,
            // so the crop box is right but the object in it may not be — a real, if rare, source of
            // "the snapshot doesn't show what was detected". X-Snapshot-Approximate lets a caller
            // (or a curl) see it happened; the card can't read a response header off an <img>.
            if (nodeResponse.IsSuccessStatusCode)
            {
                app.Logger.LogWarning(
                    "Snapshot for span {SpanId} (camera {CameraId}) fell back to the segment's first frame after a 502 at offset {OffsetSeconds}s — the crop position is correct but it is from the wrong instant.",
                    info.SpanId, cameraId, info.OffsetSeconds);
                httpContext.Response.Headers["X-Snapshot-Approximate"] = "true";
            }
        }
    }
    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Problem(Loc.T("api.timedOutWaitingForThe2"),
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(NodeUnreachable(httpContext, ex), statusCode: StatusCodes.Status502BadGateway);
    }

    if (!nodeResponse.IsSuccessStatusCode)
    {
        return Results.StatusCode((int)nodeResponse.StatusCode);
    }

    // Same day-scale, private cache reasoning as ProxyThumbnailAsync's own exact-instant lookups —
    // keyed uniquely by spanId, so a repeat view of the same card skips the network round trip.
    httpContext.Response.Headers.CacheControl = "private, max-age=86400";

    // Pass the node's own Content-Type through — image/webp for new crops, image/jpeg for legacy.
    return Results.Stream(await nodeResponse.Content.ReadAsStreamAsync(ct),
        nodeResponse.Content.Headers.ContentType?.ToString() ?? "image/jpeg");
}

var snapshotImage = async (
    Guid cameraId, long spanId, ITimelineService timeline, ICameraAccessService cameraAccess,
    IHttpClientFactory httpFactory, CancellationToken ct, HttpContext httpContext) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(httpContext.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(cameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);

    return await ProxySnapshotImageAsync(cameraId, await timeline.GetSnapshotImageInfoAsync(cameraId, spanId, ct), httpFactory, ct, httpContext);
};
app.MapGet("/snapshot-image/{cameraId:guid}/{spanId:long}", snapshotImage).RequireAuthorization("Playback.View");
// Faces: thumbnails, person covers, and the People pages' actions.
app.MapFaceEndpoints();
// The same picture for API keys: the snapshotPath a webhook sends (AlertEventDetails.SnapshotPath).
app.MapGet("/api/v1/cameras/{cameraId:guid}/events/{spanId:long}/snapshot", snapshotImage).RequireAuthorization("Playback.View");

// ── Multi-camera export ──────────────────────────────────────────────────────
// Trigger from Playback's toolbar. Async: creates the job/items and returns immediately —
// ExportJobDispatcher (a BackgroundService) picks up Queued items on its own poll cycle and does
// the actual dispatch/ffmpeg work against each camera's node. Gated the same Exports.View
// permission as the Exports page itself, rather than a separate Exports.Edit — the whole feature is
// meant to be usable by anyone who can see the results, with no distinct "can trigger but can't
// view" or "can view but can't trigger" role split called for.
apiRoutes.Post("/exports", async (HttpContext ctx, CreateExportRequest request, IExportService exportService,
    IAuditService auditService, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    if (request.CameraIds.Count == 0) return Results.BadRequest(Loc.T("api.selectAtLeastOneCamera"));
    if (request.ToUtc <= request.FromUtc) return Results.BadRequest(Loc.T("api.endTimeMustBeAfter"));
    request = request with { CameraIds = request.CameraIds.Distinct().ToList() };
    switch (ExportLimits.Check(request.CameraIds.Count, request.FromUtc, request.ToUtc))
    {
        case "cameras": return Results.BadRequest(Loc.T("api.exportTooManyCameras", new { max = ExportLimits.MaxCameras }));
        case "span": return Results.BadRequest(Loc.T("api.exportTooLong", new { days = (int)ExportLimits.MaxSpan.TotalDays }));
        case "total": return Results.BadRequest(Loc.T("api.exportTooMuch", new { max = ExportLimits.MaxCameraHours }));
    }

    // Checked here, not only by hiding cameras from the picker that built this request: unlike the
    // playback surfaces above, this creates a real, downloadable file — the most compliance-sensitive
    // step in the whole export flow per this route's own Export.Download audit comment below — so
    // it's worth the one extra check even though a client that only ever sees LarisVMS's own picker
    // could never construct a disallowed request in the first place.
    //
    // Results.Problem with an explicit status rather than Results.Forbid(): under cookie
    // authentication, Forbid()'s default handling can redirect to AccessDeniedPath instead of
    // returning a clean 403 to a fetch() caller, which every other domain-specific rejection on this
    // route already avoids the same way (see the 503/504 Results.Problem calls below).
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Export, ct);
    if (accessible is not null && request.CameraIds.Any(id => !accessible.Contains(id)))
        return Results.Problem(Loc.T("api.youDontHaveExportAccess"),
            statusCode: StatusCodes.Status403Forbidden);

    var userId = ctx.User.ActorId() ?? string.Empty;
    var userName = ctx.User.Identity?.Name;
    // Redaction areas, re-serialized in the zone polygon format rather than stored as sent: each
    // polygon needs 3+ points inside the frame, and anything else is dropped.
    var redactions = new Dictionary<Guid, string>();
    foreach (var (cameraId, polygons) in request.Redactions ?? [])
    {
        var valid = polygons
            .Where(p => p.Count is >= 3 and <= 200 && p.All(pt => pt.Length == 2 && pt.All(v => double.IsFinite(v))))
            .Select(p => new { points = p.Select(pt => new[] { Math.Clamp(pt[0], 0, 1), Math.Clamp(pt[1], 0, 1) }) })
            .Take(50).ToList();
        if (valid.Count > 0 && request.CameraIds.Contains(cameraId))
            redactions[cameraId] = System.Text.Json.JsonSerializer.Serialize(valid);
    }

    var job = await exportService.CreateJobAsync(request.CameraIds, request.FromUtc, request.ToUtc, userId, userName,
        redactions.Count > 0 ? redactions : null, request.IncludePlayer, request.ConvertH265, ct);
    await auditService.LogAsync("Export.Create", userId, userName, ctx.Connection.RemoteIpAddress?.ToString(),
        $"{request.CameraIds.Count} camera(s), {request.FromUtc:u} - {request.ToUtc:u}" +
        (redactions.Count > 0 ? $", with redacted areas on {redactions.Count} camera(s)" : "") +
        (request.IncludePlayer ? ", with the standalone player" + (request.ConvertH265 ? " (H.265 converted to H.264)" : "") : ""), ct);
    return Results.Json(new { jobId = job.Id });
}).RequireAuthorization("Exports.View").RequireRateLimiting("per-user");

// Download proxy — same "browser only ever talks to this host, IIS relays every byte" shape as
// /playback-segment above, but with Content-Disposition: attachment (via Results.Stream's
// fileDownloadName), since this is the first proxy route meant to be saved rather than played
// inline through MSE.
var exportDownload = async (
    HttpContext ctx, Guid exportItemId, IExportService exportService, IAuditService auditService,
    IHttpClientFactory httpFactory, ICameraAccessService cameraAccess, IPermissionService permissions,
    ApplicationDbContext db, CancellationToken ct) =>
{
    var access = await LarisVMS.Web.Services.ExportAccess.ForAsync(ctx.User, cameraAccess, permissions, ct);
    if (await access.DownloadForbiddenAsync(db, exportItemId, ct) is { } forbidden) return forbidden;
    var info = await exportService.GetDownloadInfoAsync(exportItemId, ct);
    if (info is null) return Results.NotFound();
    if (info.NodeIp is null || info.NodeLivePort is null || info.NodeMediaSigningKey is null)
    {
        return Results.Problem(
            Loc.T("api.thisExportNodeHasntReported"),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    // Logged once the item resolves and before any bytes move, not after the transfer completes — a
    // download that was started and then abandoned mid-transfer still means footage left the system,
    // which is exactly what this entry exists to record. Of the whole export flow this is the most
    // compliance-sensitive step (completed data exfiltration, not just viewing) and it had no audit
    // coverage at all before.
    await auditService.LogAsync("Export.Download",
        ctx.User.ActorId(),
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(),
        LarisVMS.Core.ExportFileName.Friendly(info.FilePath), ct);

    var token = MediaToken.IssueForExportDownload(exportItemId, info.FilePath, info.NodeMediaSigningKey, TimeSpan.FromSeconds(30));
    var nodeUri = $"http://{info.NodeIp}:{info.NodeLivePort}/export-file/{exportItemId}" +
        $"?path={Uri.EscapeDataString(info.FilePath)}&token={Uri.EscapeDataString(token)}";

    var client = httpFactory.CreateClient(LarisVMS.Core.Security.NodeTlsTargets.HttpClientName);
    client.Timeout = TimeSpan.FromSeconds(25);
    HttpResponseMessage nodeResponse;
    try
    {
        // See MediaTokenRequest's own doc comment: also sent as ?token= above for a node that
        // hasn't updated yet.
        nodeResponse = await client.SendAsync(MediaTokenRequest.Create(HttpMethod.Get, nodeUri, token),
            HttpCompletionOption.ResponseHeadersRead, ct);
    }
    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Problem(Loc.T("api.timedOutWaitingForThe2"),
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.Problem(NodeUnreachable(ctx, ex), statusCode: StatusCodes.Status502BadGateway);
    }

    if (!nodeResponse.IsSuccessStatusCode)
    {
        return Results.StatusCode((int)nodeResponse.StatusCode);
    }

    // The node's path: a Windows one on a Linux server (or the reverse) still yields just the name.
    var fileName = LarisVMS.Core.ExportFileName.Friendly(info.FilePath);
    return Results.Stream(await nodeResponse.Content.ReadAsStreamAsync(ct), "video/mp4", fileDownloadName: fileName);
};
app.MapGet("/export-download/{exportItemId:guid}", exportDownload).RequireAuthorization("Exports.View");
app.MapGet("/api/v1/exports/items/{exportItemId:guid}/download", exportDownload).RequireAuthorization("Exports.View");

// Exports page's auto-refresh poll — same data ListJobsAsync already feeds the page's initial
// server-render, just as JSON so the page can redraw its own table on an interval without a full
// reload. Deliberately returns every job on every poll rather than a since/delta query: the list is
// small (exports are an occasional, manually-triggered action, not a high-volume feed) and a full
// snapshot means the client-side renderer never has to reconcile a partial update.
apiRoutes.Get("/exports", async (HttpContext ctx, IExportService exportService, ApplicationDbContext db,
    ICameraAccessService cameraAccess, IPermissionService permissions, CancellationToken ct) =>
{
    var access = await LarisVMS.Web.Services.ExportAccess.ForAsync(ctx.User, cameraAccess, permissions, ct);
    var jobs = (await exportService.ListJobsAsync(ct)).Where(access.CanSee).ToList();
    // Polled every few seconds while an export runs, so only the names are read.
    var cameraNames = await db.Cameras.AsNoTracking().Select(c => new { c.Id, c.Name }).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
    var nodeNames = await db.Nodes.AsNoTracking().Select(n => new { n.Id, n.Name }).ToDictionaryAsync(n => n.Id, n => n.Name, ct);

    return Results.Json(jobs.Select(j => new
    {
        id = j.Id,
        createdUtc = j.CreatedUtc,
        requestedByUserName = j.RequestedByUserName,
        fromUtc = j.FromUtc,
        toUtc = j.ToUtc,
        status = j.Status.ToString(),
        includePlayer = j.IncludePlayer,
        items = j.Items.Select(i => new
        {
            id = i.Id,
            cameraId = i.CameraId,
            cameraName = cameraNames.GetValueOrDefault(i.CameraId) ?? Loc.T("common.deletedCamera"),
            nodeName = i.NodeId is { } nid ? nodeNames.GetValueOrDefault(nid) : null,
            status = i.Status.ToString(),
            errorMessage = i.ErrorMessage,
            outputSizeBytes = i.OutputSizeBytes,
            redacted = i.RedactionJson != null,
            converted = i.ConvertedFilePath != null
        })
    }));
}).RequireAuthorization("Exports.View");

// Trash button: best-effort tells each Done item's owning node to remove its output file (the
// node's own StorageManager sweep is the 7-day backstop if this doesn't reach it — see
// SweepExportsDirectory), then removes the job/items rows regardless of whether the node calls
// succeeded. Refuses (400) while any item is still Queued/Running — see
// ExportJobDeletionInfo's own doc comment for why.
apiRoutes.Delete("/exports/{jobId:guid}", async (
    HttpContext ctx, Guid jobId, IExportService exportService, IHttpClientFactory httpFactory,
    ICameraAccessService cameraAccess, IPermissionService permissions, ApplicationDbContext db, IAuditService auditService,
    CancellationToken ct) =>
{
    var job = await LarisVMS.Web.Services.ExportAccess.JobAsync(db, jobId, ct);
    if (job is null) return Results.NotFound();
    var access = await LarisVMS.Web.Services.ExportAccess.ForAsync(ctx.User, cameraAccess, permissions, ct);
    if (!access.CanManage(job))
        return Results.Problem(Loc.T("api.onlyThePersonWhoMade"), statusCode: StatusCodes.Status403Forbidden);
    var info = await exportService.GetDeletionInfoAsync(jobId, ct);
    if (info is null) return Results.NotFound();
    if (!info.CanDelete) return Results.BadRequest(info.Reason);

    foreach (var file in info.Files)
    {
        if (file.NodeIp is null || file.NodeLivePort is null || file.NodeMediaSigningKey is null) continue;

        try
        {
            var token = MediaToken.IssueForExportDelete(file.ExportItemId, file.FilePath, file.NodeMediaSigningKey, TimeSpan.FromSeconds(30));
            var nodeUri = $"http://{file.NodeIp}:{file.NodeLivePort}/export-file/{file.ExportItemId}" +
                $"?path={Uri.EscapeDataString(file.FilePath)}&token={Uri.EscapeDataString(token)}";
            var client = httpFactory.CreateClient(LarisVMS.Core.Security.NodeTlsTargets.HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(10);
            // See MediaTokenRequest's own doc comment: also sent as ?token= above for a node that
            // hasn't updated yet.
            await client.SendAsync(MediaTokenRequest.Create(HttpMethod.Delete, nodeUri, token), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort — the node's own 7-day export-retention sweep cleans this up either way,
            // so an unreachable node here shouldn't block removing the (already-finished) job.
            app.Logger.LogWarning(ex, "Export {JobId}: couldn't delete the file on node {NodeIp}; the node's export sweep will remove it.",
                jobId, file.NodeIp);
        }
    }

    await exportService.DeleteJobAsync(jobId, ct);
    await auditService.LogAsync("Export.Delete", ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
        ctx.User.Identity?.Name, ctx.Connection.RemoteIpAddress?.ToString(), $"Export {jobId} deleted", ct);
    return Results.Ok();
}).RequireAuthorization("Exports.View");

// Retry button: re-queues one Failed item for ExportJobDispatcher's next poll cycle. Gated the same
// Exports.View permission as everything else on this page — see the /api/exports POST route's own
// comment for why there's no separate Exports.Edit.
apiRoutes.Post("/exports/{itemId:guid}/retry", async (HttpContext ctx, Guid itemId, IExportService exportService,
    ICameraAccessService cameraAccess, IPermissionService permissions, ApplicationDbContext db, CancellationToken ct) =>
{
    var job = await LarisVMS.Web.Services.ExportAccess.JobOfItemAsync(db, itemId, ct);
    if (job is null) return Results.NotFound();
    var access = await LarisVMS.Web.Services.ExportAccess.ForAsync(ctx.User, cameraAccess, permissions, ct);
    if (!access.CanManage(job) || !access.CanExportCamera(job.Items.First(i => i.Id == itemId).CameraId))
        return Results.Problem(Loc.T("api.onlyThePersonWhoMade2"), statusCode: StatusCodes.Status403Forbidden);
    var ok = await exportService.RetryItemAsync(itemId, ct);
    return ok ? Results.Ok() : Results.BadRequest(Loc.T("api.onlyAFailedItemCan"));
}).RequireAuthorization("Exports.View");

// Standalone player package (ExportJob.IncludePlayer): one zip with every camera's video, the
// player, the events, and a signed list of every file, for handing to an investigator. Needs export
// access to every camera in the job, like downloading each file. Streamed straight from the
// recorders; see ExportPackageStreamer.
apiRoutes.Get("/exports/{jobId:guid}/package", async (HttpContext ctx, Guid jobId, ExportPackageBuilder packages,
    IAuditService auditService, IHttpClientFactory httpFactory, ICameraAccessService cameraAccess, IPermissionService permissions,
    ApplicationDbContext db, LocaleCatalog catalog, IWebHostEnvironment env, ILoggerFactory loggerFactory, CancellationToken ct) =>
{
    var job = await LarisVMS.Web.Services.ExportAccess.JobAsync(db, jobId, ct);
    if (job is null) return Results.NotFound();
    var access = await LarisVMS.Web.Services.ExportAccess.ForAsync(ctx.User, cameraAccess, permissions, ct);
    if (!access.CanSee(job) || job.Items.Any(i => !access.CanExportCamera(i.CameraId)))
        return Results.Problem(Loc.T("server.exportAccess.youDontHaveExportAccess"), statusCode: StatusCodes.Status403Forbidden);
    if (!job.IncludePlayer) return Results.BadRequest(Loc.T("api.exportHasNoPlayer"));
    if (job.Items.Any(i => i.Status is ExportItemStatus.Queued or ExportItemStatus.Running))
        return Results.Problem(Loc.T("server.export.stillInProgress"), statusCode: StatusCodes.Status409Conflict);

    var plan = await packages.PlanAsync(jobId, ctx.User.Identity?.Name, ct);
    if (plan is null) return Results.NotFound();
    if (plan.Videos.Count == 0) return Results.Problem(Loc.T("api.exportPackageEmpty"), statusCode: StatusCodes.Status409Conflict);
    if (plan.Nodes.Values.Any(n => n.Ip is null || n.Port is null || n.MediaSigningKey is null)
        || plan.Videos.Any(v => !plan.Nodes.ContainsKey(v.NodeId)))
        return Results.Problem(Loc.T("api.thisExportNodeHasntReported"), statusCode: StatusCodes.Status503ServiceUnavailable);

    await auditService.LogAsync("Export.PackageDownload", ctx.User.ActorId(), ctx.User.Identity?.Name,
        ctx.Connection.RemoteIpAddress?.ToString(), $"{plan.DownloadName}: {plan.Videos.Count} video file(s)", ct);
    var logger = loggerFactory.CreateLogger("ExportPackage");
    try
    {
        await LarisVMS.Web.Services.ExportPackageStreamer.WriteAsync(ctx, plan, packages, httpFactory, env, catalog, logger, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        // Part of the zip is already on its way, so there's no error page to send: end the
        // connection so the browser shows the download as failed instead of saving half a package.
        logger.LogError(ex, "Export package {JobId} stopped part way.", jobId);
        if (!ctx.Response.HasStarted)
            return Results.Problem(NodeUnreachable(ctx, ex), statusCode: StatusCodes.Status502BadGateway);
        ctx.Abort();
    }
    return Results.Empty;
}).RequireAuthorization("Exports.View");

// ── Bookmarks (M18) ──────────────────────────────────────────────────────────
// Triggered from Playback's own toolbar. Roles/permissions overhaul, pass 3: creating a bookmark
// now also requires Bookmarks.Edit (its own coarse gate, distinct from Playback.View — a role can
// hold one without the other, e.g. API/Integration keeps limited Playback but never Bookmarks),
// still narrowed per-camera by CameraAccessActions.Playback — a viewer who can't play this camera
// back has nothing here worth marking either. Listing/deleting a bookmark is a server-rendered Razor
// Page (Pages/Bookmarks/Index), not a JSON API — only *creating* one happens from the JS-driven
// Playback page, so only that direction needs a route here.
apiRoutes.Post("/bookmarks", async (HttpContext ctx, CreateBookmarkRequest request,
    IBookmarkService bookmarkService, ICameraAccessService cameraAccess, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Note))
        return Results.BadRequest(Loc.T("api.enterANoteForThis"));

    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && !accessible.Contains(request.CameraId))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess"), statusCode: StatusCodes.Status403Forbidden);

    var userId = ctx.User.ActorId() ?? string.Empty;
    var bookmark = await bookmarkService.CreateAsync(request.CameraId, request.TimestampUtc, request.Note.Trim(),
        userId, ctx.User.Identity?.Name, ct);
    return Results.Json(new { id = bookmark.Id });
}).RequireAuthorization("Playback.View", "Bookmarks.Edit");

// ── Evidence locks ───────────────────────────────────────────────────────────
// Footage retention must not delete. Placing a lock needs EvidenceLocks.Create plus playback access to
// each camera; listing needs Playback.View (filtered to the cameras the user can play back). Removing
// or restoring is checked by the service itself: only the lock's creator or a Super Admin. Every change
// is audited by the service.
static async Task<EvidenceLockActor> EvidenceLockActorAsync(HttpContext ctx, IPermissionService permissions, CancellationToken ct)
{
    var granted = await permissions.GetGrantedAsync(ctx.User, ct);
    return new EvidenceLockActor(
        ctx.User.ActorId() ?? string.Empty,
        ctx.User.Identity?.Name, granted.IsAdministrator, ctx.Connection.RemoteIpAddress?.ToString());
}

static async Task<IResult> EvidenceLockCall(Func<Task<IResult>> action)
{
    try { return await action(); }
    catch (EvidenceLockValidationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
    catch (EvidenceLockForbiddenException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status403Forbidden); }
    catch (KeyNotFoundException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound); }
}

apiRoutes.Get("/evidence-locks", async (HttpContext ctx, Guid[]? cameraId, DateTime? fromUtc, DateTime? toUtc, bool? includeInactive,
    IEvidenceLockService locks, ICameraAccessService cameraAccess, IPermissionService permissions, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    IReadOnlyCollection<Guid>? cameras = cameraId is { Length: > 0 }
        ? cameraId.Where(id => accessible is null || accessible.Contains(id)).ToList()
        : accessible?.ToList();
    var result = await locks.ListAsync(cameras, fromUtc, toUtc, includeInactive ?? false,
        await EvidenceLockActorAsync(ctx, permissions, ct), ct);
    return Results.Json(result);
}).RequireAuthorization("Playback.View");

apiRoutes.Post("/evidence-locks", async (HttpContext ctx, CreateEvidenceLockRequest request,
    IEvidenceLockService locks, ICameraAccessService cameraAccess, IPermissionService permissions, CancellationToken ct) =>
{
    var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
    if (accessible is not null && request.CameraIds.Any(id => !accessible.Contains(id)))
        return Results.Problem(Loc.T("api.youDontHavePlaybackAccess2"), statusCode: StatusCodes.Status403Forbidden);

    var actor = await EvidenceLockActorAsync(ctx, permissions, ct);
    return await EvidenceLockCall(async () => Results.Json(await locks.CreateAsync(request, actor, ct)));
}).RequireAuthorization("Playback.View", "EvidenceLocks.Create");

apiRoutes.Post("/evidence-locks/{id:guid}/remove", async (HttpContext ctx, Guid id, RemoveEvidenceLockRequest request,
    IEvidenceLockService locks, IPermissionService permissions, ICameraAccessService cameraAccess, ApplicationDbContext db, CancellationToken ct) =>
{
    if (await LarisVMS.Web.Services.EvidenceLockAccess.ManageForbiddenAsync(ctx.User, id, db, permissions, cameraAccess, ct) is { } denied)
        return Results.Problem(denied, statusCode: StatusCodes.Status403Forbidden);
    var actor = await EvidenceLockActorAsync(ctx, permissions, ct);
    return await EvidenceLockCall(async () => Results.Json(await locks.RemoveAsync(id, request.Reason, actor, ct)));
}).RequireAuthorization("Playback.View");

apiRoutes.Post("/evidence-locks/{id:guid}/restore", async (HttpContext ctx, Guid id,
    IEvidenceLockService locks, IPermissionService permissions, ICameraAccessService cameraAccess, ApplicationDbContext db, CancellationToken ct) =>
{
    if (await LarisVMS.Web.Services.EvidenceLockAccess.ManageForbiddenAsync(ctx.User, id, db, permissions, cameraAccess, ct) is { } denied)
        return Results.Problem(denied, statusCode: StatusCodes.Status403Forbidden);
    var actor = await EvidenceLockActorAsync(ctx, permissions, ct);
    return await EvidenceLockCall(async () => Results.Json(await locks.RestoreAsync(id, actor, ct)));
}).RequireAuthorization("Playback.View");

// ── Notifications (per user) ────────────────────────────────────────────────
// Every endpoint here acts only on the signed-in user's own notifications and devices.
static string CurrentUserId(HttpContext ctx) => ctx.User.ActorId() ?? string.Empty;

// The on-premises transport: one Server-Sent Events stream per open tab (notifications.js). A comment
// line every 25 s keeps proxies from closing an idle stream.
app.MapGet("/api/notifications/stream", async (HttpContext ctx, NotificationHub hub, ISettingsResolver settings, CancellationToken ct) =>
{
    var userId = CurrentUserId(ctx);
    if (userId.Length == 0) return Results.Unauthorized();
    if (!await settings.GetAsync(NotificationSettings.OnPremEnabled, true, ct: ct)) return Results.NoContent();

    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";
    using var subscription = hub.Subscribe(userId);
    await ctx.Response.WriteAsync(": connected\n\n", ct);
    await ctx.Response.Body.FlushAsync(ct);
    try
    {
        while (!ct.IsCancellationRequested)
        {
            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
            heartbeat.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                if (!await subscription.Reader.WaitToReadAsync(heartbeat.Token))
                {
                    // Closed because this person opened too many newer streams (NotificationHub): a
                    // long retry, so a tab left open behind many others doesn't keep reconnecting.
                    await ctx.Response.WriteAsync("retry: 300000\n\n", ct);
                    break;
                }
                while (subscription.Reader.TryRead(out var json))
                    await ctx.Response.WriteAsync($"event: notification\ndata: {json}\n\n", ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await ctx.Response.WriteAsync(": ping\n\n", ct);
            }
            await ctx.Response.Body.FlushAsync(ct);
        }
    }
    catch (OperationCanceledException) { /* tab closed */ }
    return Results.Empty;
}).RequireAuthorization();

// What this browser should do: which transports are on, and the public keys/config it needs to subscribe.
app.MapGet("/api/notifications/config", async (ISettingsResolver settings, IEmailService email, CancellationToken ct) =>
{
    var config = await NotificationSettings.LoadAsync(settings, ct);
    return Results.Json(new
    {
        onPrem = config.OnPrem,
        webPush = config.WebPush ? new { publicKey = config.Vapid!.PublicKey } : null,
        fcm = config.Fcm ? new { webConfig = System.Text.Json.JsonDocument.Parse(config.FcmWebConfigJson!).RootElement, vapidKey = config.FcmPublicVapidKey } : null,
        email = config.Email && await email.IsConfiguredAsync(ct),
    });
}).RequireAuthorization();

app.MapGet("/api/notifications/devices", async (HttpContext ctx, ApplicationDbContext db, CancellationToken ct) =>
{
    var userId = CurrentUserId(ctx);
    var devices = await db.PushSubscriptions.AsNoTracking().Where(p => p.UserId == userId)
        .OrderByDescending(p => p.CreatedAt)
        .Select(p => new { p.Id, kind = p.Kind.ToString(), p.DeviceLabel, p.CreatedAt, p.LastSuccessAt, p.Endpoint })
        .ToListAsync(ct);
    return Results.Json(devices);
}).RequireAuthorization();

app.MapPost("/api/notifications/devices", async (HttpContext ctx, RegisterPushDeviceRequest request, ApplicationDbContext db, CancellationToken ct) =>
{
    var userId = CurrentUserId(ctx);
    if (userId.Length == 0) return Results.Unauthorized();
    if (!Enum.TryParse<PushSubscriptionKind>(request.Kind, true, out var kind) || string.IsNullOrWhiteSpace(request.Endpoint) || request.Endpoint.Length > ApplicationDbContext.MaxPushEndpointLength)
        return Results.Problem(Loc.T("api.thisBrowserPushRegistrationWasnt"), statusCode: StatusCodes.Status400BadRequest);
    if (kind == PushSubscriptionKind.WebPush && (string.IsNullOrWhiteSpace(request.P256dh) || string.IsNullOrWhiteSpace(request.Auth)
            || !Uri.TryCreate(request.Endpoint, UriKind.Absolute, out var endpointUri) || endpointUri.Scheme != Uri.UriSchemeHttps))
        return Results.Problem(Loc.T("api.thisBrowserPushRegistrationWasnt"), statusCode: StatusCodes.Status400BadRequest);
    // The server posts to this address, so it has to be a browser maker's push service — not
    // something on the server's own network.
    if (kind == PushSubscriptionKind.WebPush && !LarisVMS.Infrastructure.Security.OutboundGuard.IsKnownPushService(new Uri(request.Endpoint)))
        return Results.Problem(Loc.T("api.thisBrowserUsesAPush"), statusCode: StatusCodes.Status400BadRequest);

    // One row per endpoint: re-registering (or another user signing in on the same browser) moves it.
    var existing = await db.PushSubscriptions.FirstOrDefaultAsync(p => p.Endpoint == request.Endpoint, ct);
    // Moving a Web Push endpoint to another user takes the same subscription secret that browser
    // holds, so knowing someone's endpoint alone can't take their notifications over.
    if (existing is not null && existing.UserId != userId && kind == PushSubscriptionKind.WebPush
        && existing.Kind == PushSubscriptionKind.WebPush && !string.Equals(existing.Auth, request.Auth, StringComparison.Ordinal))
        return Results.Problem(Loc.T("api.thisPushRegistrationBelongsTo"), statusCode: StatusCodes.Status409Conflict);
    if (existing is null)
    {
        existing = new LarisVMS.Core.Entities.PushSubscription { Id = Guid.NewGuid(), Endpoint = request.Endpoint };
        db.PushSubscriptions.Add(existing);
    }
    existing.UserId = userId;
    existing.Kind = kind;
    existing.P256dh = request.P256dh;
    existing.Auth = request.Auth;
    existing.DeviceLabel = request.DeviceLabel?.Length > 200 ? request.DeviceLabel[..200] : request.DeviceLabel;
    existing.CreatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);

    // A handful of browsers per person; beyond that, the oldest registrations go.
    const int MaxDevicesPerUser = 10;
    var stale = await db.PushSubscriptions.Where(p => p.UserId == userId).OrderByDescending(p => p.CreatedAt)
        .Skip(MaxDevicesPerUser).ToListAsync(ct);
    if (stale.Count > 0)
    {
        db.PushSubscriptions.RemoveRange(stale);
        await db.SaveChangesAsync(ct);
    }
    return Results.Json(new { existing.Id });
}).RequireAuthorization();

app.MapDelete("/api/notifications/devices/{id:guid}", async (HttpContext ctx, Guid id, ApplicationDbContext db, CancellationToken ct) =>
{
    var userId = CurrentUserId(ctx);
    await db.PushSubscriptions.Where(p => p.Id == id && p.UserId == userId).ExecuteDeleteAsync(ct);
    return Results.NoContent();
}).RequireAuthorization();

app.MapPost("/api/notifications/test", async (HttpContext ctx, INotificationService notifications, CancellationToken ct) =>
    Results.Json(await notifications.SendTestAsync(CurrentUserId(ctx), ct))).RequireAuthorization().RequireRateLimiting("per-user");

await app.RunAsync();

// One-directional relay (node -> browser) frame by frame, not message by message — a fragment
// larger than the read buffer arrives across multiple ReceiveAsync calls with EndOfMessage=false
// until the last one, and forwarding each frame as received (with whatever EndOfMessage it carried)
// reassembles correctly on the browser side without this proxy ever needing to buffer a whole message.
static async Task ProxyLiveViewAsync(WebSocket node, WebSocket browser, CancellationToken ct)
{
    var buffer = new byte[64 * 1024];
    try
    {
        while (node.State == WebSocketState.Open && browser.State == WebSocketState.Open)
        {
            var result = await node.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) break;
            await browser.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, ct);
        }
    }
    catch (OperationCanceledException) { /* the viewer went away: the normal end of a relay */ }
    catch (WebSocketException) { /* either side dropped the connection mid-relay */ }
    finally
    {
        await CloseRelayAsync(node, browser);
    }
}

// Object detection plan decision 6: unlike ProxyLiveViewAsync's pure byte relay, each tick here is
// parsed, enriched with a color per box (Node/Vision Service have no database access — this proxy
// is the only tier that can attach one), and re-serialized before being forwarded to the browser.
// A single malformed or unparseable tick is skipped rather than tearing down the whole viewer
// connection over it — the next poll (at most ~150ms later, per DetectionOverlayHandler's own
// cadence) supersedes it anyway.
static async Task ProxyDetectionOverlayAsync(WebSocket node, WebSocket browser, DetectedObjectCategoryColorCache colorCache, string speedUnit, CancellationToken ct,
    bool showFaces = false)
{
    var buffer = new byte[64 * 1024];
    // The re-serialize below has to land as the camelCase this app's JS everywhere else expects
    // (Results.Json — the framework's own default for Minimal APIs — and this app's own
    // hand-written anonymous-object endpoints both already use it). Confirmed live as the reason no
    // box ever drew despite the socket streaming real data every tick: plain SerializeToUtf8Bytes
    // with no options defaults to PascalCase, live-view.js's draw() reads box.movementState/box.x/
    // etc., and a property read against the wrong casing is silently undefined in JS — canvas draws
    // NaN coordinates as a no-op, no exception anywhere in the chain. Built once per connection, not
    // per tick — this loop runs at ~6.7Hz for as long as a viewer has the overlay open.
    var camelCaseJson = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
    try
    {
        while (node.State == WebSocketState.Open && browser.State == WebSocketState.Open)
        {
            using var messageBuffer = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await node.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) return;
                await messageBuffer.WriteAsync(buffer.AsMemory(0, result.Count), ct);
            } while (!result.EndOfMessage);
            var receivedAt = System.Diagnostics.Stopwatch.GetTimestamp();

            VisionLiveDetectionsResponse? snapshot;
            try
            {
                snapshot = System.Text.Json.JsonSerializer.Deserialize<VisionLiveDetectionsResponse>(messageBuffer.ToArray());
            }
            catch (System.Text.Json.JsonException)
            {
                continue;
            }
            if (snapshot is null) continue;

            var enriched = new List<object>(snapshot.Boxes.Count);
            foreach (var box in snapshot.Boxes)
            {
                var colorHex = await colorCache.GetColorAsync(box.Category, ct);
                enriched.Add(new
                {
                    box.TrackId, box.Category, box.Label, box.MovementState,
                    box.X, box.Y, box.W, box.H, box.Confidence, ColorHex = colorHex,
                    CategoryText = Loc.TOr("detection.category." + box.Category.ToLowerInvariant(), box.Category),
                    LabelText = CocoCategoryMap.LocalizedClassName(box.Label),
                    ColorText = string.IsNullOrEmpty(box.Color) ? box.Color : ObjectColors.Display(box.Color),
                    box.Color, SpeedText = box.SpeedKph is { } kph ? SpeedUnits.Format(kph, speedUnit) : null,
                    PersonId = showFaces ? box.PersonId : null,
                    PersonName = showFaces ? box.PersonName : null,
                    FaceX = showFaces ? box.FaceX : null, FaceY = showFaces ? box.FaceY : null,
                    FaceW = showFaces ? box.FaceW : null, FaceH = showFaces ? box.FaceH : null,
                });
            }

            // AgeMs is a duration computed entirely on Vision Service's own clock (see
            // VisionLiveDetectionsResponse's doc comment), so no hop in this chain ever has to compare
            // its own clock against a different machine's. This hop only adds the time it held the
            // tick itself (deserialize + per-box color lookups), measured on its own clock; otherwise
            // the browser would place these boxes that much later on the video timeline. Null (no
            // frame processed yet, or a skipped poll tick) stays null: live-view.js's hold-back queue
            // draws immediately instead of waiting forever.
            var ageMs = snapshot.AgeMs + System.Diagnostics.Stopwatch.GetElapsedTime(receivedAt).TotalMilliseconds;
            var payload = new { ageMs, boxes = enriched };
            var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload, camelCaseJson);
            await browser.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
    }
    catch (OperationCanceledException) { /* the viewer went away: the normal end of a relay */ }
    catch (WebSocketException) { /* either side dropped the connection mid-relay */ }
    finally
    {
        await CloseRelayAsync(node, browser);
    }
}

// Object detection plan pass 3c-1: a plain relay, unlike ProxyDetectionOverlayAsync above — Node
// already serializes camelCase (MotionZoneOverlayHandler's own CamelCaseJson) and the payload needs
// no DB augmentation, so there is nothing for this tier to parse or rebuild per tick.
static async Task ProxyMotionZoneScoresAsync(WebSocket node, WebSocket browser, CancellationToken ct)
{
    var buffer = new byte[16 * 1024];
    try
    {
        while (node.State == WebSocketState.Open && browser.State == WebSocketState.Open)
        {
            using var messageBuffer = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await node.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) return;
                await messageBuffer.WriteAsync(buffer.AsMemory(0, result.Count), ct);
            } while (!result.EndOfMessage);

            await browser.SendAsync(messageBuffer.ToArray(), WebSocketMessageType.Text, endOfMessage: true, ct);
        }
    }
    catch (OperationCanceledException) { /* the viewer went away: the normal end of a relay */ }
    catch (WebSocketException) { /* either side dropped the connection mid-relay */ }
    finally
    {
        await CloseRelayAsync(node, browser);
    }
}

// Adds an operator config file (Linux: /etc/larisvms/appsettings.Production.json) right after the
// host's own appsettings*.json sources, so it overrides them but environment variables and the
// command line still override it — the same precedence appsettings.Production.json beside the program
// has on Windows.
static void InsertAfterAppSettings(ConfigurationManager configuration, string path)
{
    var source = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
    {
        Path = path,
        Optional = true,
        ReloadOnChange = true,
    };
    source.ResolveFileProvider();
    var sources = configuration.Sources;
    var lastAppSettings = -1;
    for (var i = 0; i < sources.Count; i++)
    {
        if (sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource { Path: { } p }
            && Path.GetFileName(p).StartsWith("appsettings", StringComparison.OrdinalIgnoreCase))
            lastAppSettings = i;
    }
    sources.Insert(lastAppSettings + 1, source);
}

static void EnsureWritableDirectory(string path)
{
    try
    {
        Directory.CreateDirectory(path);
        var test = Path.Combine(path, ".startup-write-test");
        File.WriteAllText(test, DateTime.UtcNow.ToString("o"));
        File.Delete(test);
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
    {
        var identity = OperatingSystem.IsWindows() ? System.Security.Principal.WindowsIdentity.GetCurrent().Name : Environment.UserName;
        var fix = OperatingSystem.IsWindows()
            ? $"icacls \"{Path.GetDirectoryName(path)}\" /grant \"{identity}:(OI)(CI)F\""
            : $"chown -R {identity} \"{Path.GetDirectoryName(path)}\"";
        throw new InvalidOperationException(
            $"Unable to initialize data protection key folder at '{path}'. " +
            $"Ensure the application identity ({identity}) has write permission to this directory, for example: {fix}", ex);
    }
}

// Closes whichever ends of a relay are still open. Best-effort: by the time a relay ends, one side
// has usually already gone, and its close handshake can fail in any number of ways.
static async Task CloseRelayAsync(WebSocket node, WebSocket browser)
{
    foreach (var socket in new[] { browser, node })
    {
        if (socket.State != WebSocketState.Open) continue;
        // CloseAsync waits for the other end to answer, which one that has gone away never does.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token); }
        catch (Exception) { /* already closed or aborted by the other end; nothing left to do */ }
    }
}

static void AddEarlyParameter(System.Data.Common.DbCommand command, string name, object value)
{
    var parameter = command.CreateParameter();
    parameter.ParameterName = name;
    parameter.Value = value;
    command.Parameters.Add(parameter);
}
