using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace BlueMail.UnitTests.Conventions;

public class AuditLabelTests
{
    /// <summary>The admin center shows an action without a text as its bare code (BUG-523).</summary>
    [Fact]
    public void Every_audited_action_has_a_text_in_the_admin_center()
    {
        var actions = Directory.EnumerateFiles(Path.Combine(Repo.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "(?:AuditEntry\\(|Audit\\(|WriteAuditAsync\\(audit, me, )(?:[^\",;)]*\\? )?\"([a-z_]+(?:\\.[a-z_]+)+)\"(?: : \"([a-z_.]+)\")?"))
            .SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value }).Where(a => a.Length > 0).ToHashSet();
        actions.Should().Contain(["calendar.share", "forwarding.delete", "queue.retry", "migration.batch.run", "calendar.publish"]);
        foreach (var lang in new[] { "en", "vi" })
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Repo.Root, "src", "BlueMail.Infrastructure", "Localization", "Resources", lang + ".json")));
            actions.Where(a => !doc.RootElement.TryGetProperty("mail.center.audit." + a, out _)).Should().BeEmpty($"{lang}.json needs mail.center.audit.<action> for each");
        }
    }
}
