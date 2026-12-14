using System.Security.Claims;
using BlueMail.Api.Auth;
using BlueMail.Application.Common;
using BlueMail.Infrastructure.Configuration;

namespace BlueMail.UnitTests.Identity;

/// <summary>docs/13 3.3, 3.6: a BlueID user access token (contract 5.3) becomes a BlueMail caller.</summary>
public class BlueIdCallerTests
{
    private static ClaimsPrincipal Token(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "BlueID"));

    private static readonly (string, string)[] Lan =
    [
        ("sub", "6f1c2a7e-6c0e-4b0e-9a55-0c1c8f3d2b11"), ("tid", "0b9f3c1e-1111-4b0e-9a55-0c1c8f3d2b11"), ("sid", "e4a1"), ("idtyp", "user"),
        ("email", "lan@acme.vn"), ("name", "Nguyễn Thị Lan"), ("locale", "vi"), ("zoneinfo", "Asia/Ho_Chi_Minh"),
        ("roles", "Mail.Admin"), ("lic", "mail.standard"),
    ];

    [Fact]
    public void A_guest_token_has_no_person_here_and_a_member_token_does()
    {
        // D52: a B2B guest (acct = guest, contract 4.1) is served by their home organisation.
        var guest = Token([.. Lan, ("acct", "guest")]);
        BlueIdApiAuthentication.IsGuest(guest).Should().BeTrue();
        BlueIdApiAuthentication.Caller(guest).Should().BeNull();
        var member = Token([.. Lan, ("acct", "member")]);
        BlueIdApiAuthentication.IsGuest(member).Should().BeFalse();
        BlueIdApiAuthentication.Caller(member).Should().NotBeNull();
        BlueIdApiAuthentication.IsGuest(Token(Lan)).Should().BeFalse("tokens before acct existed are members");
    }

    [Fact]
    public void A_user_token_gives_the_person_roles_and_licence()
    {
        var c = BlueIdApiAuthentication.Caller(Token(Lan))!;
        c.Person.Sub.Should().Be("6f1c2a7e-6c0e-4b0e-9a55-0c1c8f3d2b11");
        c.Person.Email.Should().Be("lan@acme.vn");
        c.Person.DisplayName.Should().Be("Nguyễn Thị Lan");
        c.Person.Locale.Should().Be("vi");
        c.Person.TimeZone.Should().Be("Asia/Ho_Chi_Minh");
        c.Person.HasMailLicense.Should().BeTrue();
        c.Sid.Should().Be("e4a1");
        c.Roles.Should().Contain("Mail.Admin");
        BlueIdKeys.Of(c.Person.Sub).Should().Be(Guid.Parse("6f1c2a7e-6c0e-4b0e-9a55-0c1c8f3d2b11"));
    }

    [Fact]
    public void App_tokens_and_incomplete_tokens_are_not_callers()
    {
        BlueIdApiAuthentication.Caller(Token([.. Lan.Where(c => c.Item1 != "idtyp"), ("idtyp", "app")])).Should().BeNull();
        foreach (var needed in new[] { "sub", "tid", "sid", "email" })
        {
            BlueIdApiAuthentication.Caller(Token([.. Lan.Where(c => c.Item1 != needed)])).Should().BeNull(needed);
        }

        // preferred_username stands in for email; no licence → no mailbox.
        var c = BlueIdApiAuthentication.Caller(Token([.. Lan.Where(c => c.Item1 is not ("email" or "lic")), ("preferred_username", "lan@acme.vn")]))!;
        c.Person.Email.Should().Be("lan@acme.vn");
        c.Person.HasMailLicense.Should().BeFalse();
    }

    [Fact]
    public void Roles_map_to_mail_permissions()
    {
        BlueIdApiAuthentication.PermissionsFor(new HashSet<string> { "Mail.Admin" }).Should().BeEquivalentTo(Permissions.TenantAdmin);
        BlueIdApiAuthentication.PermissionsFor(new HashSet<string> { "Mail.ComplianceReader" }).Should().Equal(Permissions.AdminComplianceView);
        BlueIdApiAuthentication.PermissionsFor(new HashSet<string> { "Drive.Admin" }).Should().BeEmpty("roles of another product give nothing here");
        BlueIdApiAuthentication.PermissionsFor(new HashSet<string>()).Should().NotContain(Permissions.Platform);
        BlueIdApiAuthentication.PermissionsFor(new HashSet<string> { "Mail.Admin" }).Should().NotContain(Permissions.Platform);
        BlueIdApiAuthentication.PermissionsFor(new HashSet<string> { "Mail.PlatformAdmin" })
            .Should().BeEquivalentTo(Permissions.For(isPlatformAdmin: true, isTenantAdmin: false), "the same as the embedded platform administrator");
    }

    [Fact]
    public void The_BlueID_admin_role_MAIL_ADMIN_makes_a_mail_administrator()
    {
        // BlueID 1.27: product admin roles of the whole tenant in bid_admin_roles; the product decides what they open (contract 3.1).
        var person = Lan.Where(c => c.Item1 != "roles").ToArray();
        BlueIdApiAuthentication.Caller(Token(person))!.Roles.Should().NotContain("Mail.Admin");
        var admin = BlueIdApiAuthentication.Caller(Token([.. person, ("bid_admin_roles", "MAIL_ADMIN")]))!;
        admin.Roles.Should().Contain("Mail.Admin");
        BlueIdApiAuthentication.PermissionsFor(admin.Roles).Should().BeEquivalentTo(Permissions.TenantAdmin);
        BlueIdApiAuthentication.Caller(Token([.. person, ("bid_admin_roles", "CHAT_ADMIN"), ("bid_admin_roles", "USER_ADMIN")]))!
            .Roles.Should().BeEmpty("another product's admin role or a BlueID role gives nothing in mail");
    }

    [Fact]
    public void Platform_administration_needs_BlueIDs_platform_operator_who_is_also_a_mail_administrator()
    {
        // docs/13 R8, D49: BlueID adds no application role; PLATFORM_ADMIN (platform tenant only) and MAIL_ADMIN in one token.
        var person = Lan.Where(c => c.Item1 != "roles").ToArray();
        var both = BlueIdApiAuthentication.Caller(Token([.. person, ("bid_admin_roles", "PLATFORM_ADMIN"), ("bid_admin_roles", "MAIL_ADMIN")]))!;
        both.Roles.Should().Contain("Mail.PlatformAdmin");
        BlueIdApiAuthentication.PermissionsFor(both.Roles).Should().BeEquivalentTo(Permissions.For(isPlatformAdmin: true, isTenantAdmin: true));

        BlueIdApiAuthentication.Caller(Token([.. person, ("bid_admin_roles", "PLATFORM_ADMIN")]))!.Roles
            .Should().BeEmpty("a platform operator without the mail administrator role does not run mail");
        BlueIdApiAuthentication.Caller(Token([.. person, ("bid_admin_roles", "MAIL_ADMIN")]))!.Roles
            .Should().NotContain("Mail.PlatformAdmin", "a tenant's mail administrator");
        BlueIdApiAuthentication.Caller(Token([.. person, ("roles", "Mail.PlatformAdmin")]))!.Roles
            .Should().NotContain("Mail.PlatformAdmin", "the platform role never comes from the roles claim");
    }
}
