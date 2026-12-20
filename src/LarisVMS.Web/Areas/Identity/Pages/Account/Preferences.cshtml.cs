using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Interfaces;
using LarisVMS.Core.Localization;
using LarisVMS.Web.Services;

namespace LarisVMS.Web.Areas.Identity.Pages.Account;

/// <summary>The signed-in user's own preferences: for now, the page a visit starts on, in a browser
/// and in the installed phone app (<see cref="StartPage"/>).</summary>
[Authorize]
[Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("per-user")]
public class PreferencesModel(
    UserManager<ApplicationUser> userManager,
    IPermissionService permissions,
    IUserPreferenceService preferences) : PageModel
{
    public List<StartPage.Choice> Choices { get; private set; } = [];
    public StartPage.Choice BrowserDefault { get; private set; } = StartPage.All[0];
    public StartPage.Choice AppDefault { get; private set; } = StartPage.All[0];

    /// <summary>The saved keys; empty means the default.</summary>
    [BindProperty] public string? BrowserStart { get; set; }
    [BindProperty] public string? AppStart { get; set; }

    public string? Message { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var userId = userManager.GetUserId(User);
        if (userId is null) return Challenge();
        await LoadAsync(userId, fromSaved: true);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var userId = userManager.GetUserId(User);
        if (userId is null) return Challenge();
        var granted = await permissions.GetGrantedAsync(User, HttpContext.RequestAborted);
        var choices = StartPage.Available(granted);

        // Anything not on this user's list (or the default itself) is stored as "the default".
        string Normalize(string? key, StartPage.Choice fallback) =>
            choices.FirstOrDefault(c => c.Key == key) is { } c && c != fallback ? c.Key : "";

        await preferences.SetAsync(userId, StartPage.BrowserKey, Normalize(BrowserStart, StartPage.Default(granted, app: false)), HttpContext.RequestAborted);
        await preferences.SetAsync(userId, StartPage.AppKey, Normalize(AppStart, StartPage.Default(granted, app: true)), HttpContext.RequestAborted);
        Message = Loc.T("account.preferences.saved");
        await LoadAsync(userId, fromSaved: true);
        return Page();
    }

    private async Task LoadAsync(string userId, bool fromSaved)
    {
        var granted = await permissions.GetGrantedAsync(User, HttpContext.RequestAborted);
        Choices = StartPage.Available(granted);
        BrowserDefault = StartPage.Default(granted, app: false);
        AppDefault = StartPage.Default(granted, app: true);
        if (!fromSaved) return;
        var saved = await preferences.GetAllAsync(userId, HttpContext.RequestAborted);
        BrowserStart = StartPage.Resolve(granted, saved, app: false).Key;
        AppStart = StartPage.Resolve(granted, saved, app: true).Key;
    }
}
