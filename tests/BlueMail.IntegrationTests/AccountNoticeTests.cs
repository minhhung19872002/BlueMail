using System.Net;
using System.Text.RegularExpressions;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>New sign-in alerts and "forgot password" (PROMPT 13 security).</summary>
[Collection(StackCollection.Name)]
public partial class AccountNoticeTests(StackFixture stack)
{
    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex Antiforgery();

    private async Task<HttpResponseMessage> PostForm(string userAgent, string path, Dictionary<string, string> fields)
    {
        var browser = stack.Identity.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        browser.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        var page = await (await browser.GetAsync(path)).Content.ReadAsStringAsync();
        fields["__RequestVerificationToken"] = Antiforgery().Match(page).Groups[1].Value;
        return await browser.PostAsync(path, new FormUrlEncodedContent(fields));
    }

    private Task<HttpResponseMessage> SignIn(string email, string userAgent) =>
        PostForm(userAgent, "/account/login", new() { ["Email"] = email, ["Password"] = StackFixture.UserPassword });

    private async Task<int> Count(string to, string subject)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        return await (from m in db.Messages.IgnoreQueryFilters()
                      join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                      join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                      where u.PrimaryEmail == to && m.Subject == subject
                      select m.Id).CountAsync();
    }

    private static string Status(string html) => Regex.Match(html, "<p role=\"status\">([^<]*)</p>").Groups[1].Value;
}
