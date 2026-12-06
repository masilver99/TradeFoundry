using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services.Social;

namespace TradeFoundry.Pages.Settings;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SocialSettingsModel(TradeFoundryDb database, SocialShareService sharing) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid JournalId { get; set; }
    public IReadOnlyList<SocialAccount> Accounts { get; private set; } = [];
    public SocialOptions Options { get; private set; } = new();
    public string? FlashMessage { get; private set; }
    public string? FlashKind { get; private set; }
    public string BasePath => $"/journal/{JournalId:D}/settings/social";

    public IActionResult OnGet()
    {
        if (database.GetJournal(JournalId) is null) return NotFound();
        Load();
        FlashMessage = TempData["FlashMessage"] as string;
        FlashKind = TempData["FlashKind"] as string ?? "success";
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAccountAsync(string platform, bool enabled, string? handle, string? server, string? credential, bool clearCredential,
        string? linkPolicy, CancellationToken cancellationToken)
    {
        if (database.GetJournal(JournalId) is null || !SocialPlatforms.IsValid(platform)) return NotFound();
        return await Flash(async () =>
        {
            var account = await sharing.SaveAccountAsync(platform, enabled, handle ?? "", server ?? "", credential, clearCredential, linkPolicy ?? "", cancellationToken);
            return string.IsNullOrWhiteSpace(credential)
                ? $"{SocialPlatforms.Label(platform)} settings saved."
                : $"{SocialPlatforms.Label(platform)} connected as {account.Handle}.";
        });
    }

    public async Task<IActionResult> OnPostTestAsync(string platform, CancellationToken cancellationToken)
    {
        if (database.GetJournal(JournalId) is null || !SocialPlatforms.IsValid(platform)) return NotFound();
        return await Flash(async () =>
        {
            var account = await sharing.TestAccountAsync(platform, cancellationToken);
            return $"{SocialPlatforms.Label(platform)} is connected as {account.Handle}."
                + (account.CredentialExpiresUtc is { } expires ? $" The token is valid until {expires.ToLocalTime():MMM d, yyyy}." : "");
        });
    }

    public IActionResult OnPostSaveOptions(string? units, string? cardFooter, string? mastodonReplyVisibility)
    {
        if (database.GetJournal(JournalId) is null) return NotFound();
        if ((cardFooter ?? "").Length > 80)
        {
            TempData["FlashMessage"] = "Keep the card footer within 80 characters.";
            TempData["FlashKind"] = "error";
            return Redirect(BasePath);
        }
        database.SaveSocialOptions(new SocialOptions(SocialUnits.IsValid(units) ? units! : SocialUnits.Currency, (cardFooter ?? "").Trim(),
            mastodonReplyVisibility is "public" or "unlisted" or "private" ? mastodonReplyVisibility : "unlisted"));
        TempData["FlashMessage"] = "Sharing preferences saved.";
        return Redirect(BasePath);
    }

    private async Task<IActionResult> Flash(Func<Task<string>> work)
    {
        try { TempData["FlashMessage"] = await work(); }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            TempData["FlashMessage"] = ex is TaskCanceledException ? "The platform didn't answer in time. Try again." : ex.Message;
            TempData["FlashKind"] = "error";
        }
        return Redirect(BasePath);
    }

    private void Load()
    {
        Accounts = database.GetSocialAccounts();
        Options = database.GetSocialOptions();
    }
}
