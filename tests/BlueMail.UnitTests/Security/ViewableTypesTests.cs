using BlueMail.Application.Features.Mail;
using FluentAssertions;
using Xunit;

namespace BlueMail.UnitTests.Security;

public sealed class ViewableTypesTests
{
    /// <summary>
    /// The offline copy shows attachments from blob: URLs, which take the app's origin: a type that runs script there (HTML, SVG,
    /// XML) would be cross-site scripting by any stranger's attachment. Only these types are ever served as themselves.
    /// </summary>
    [Fact]
    public void Only_types_that_cannot_run_script_are_served_as_themselves() =>
        GetThreadHandler.Viewable.Should().BeEquivalentTo(["image/png", "image/jpeg", "image/gif", "image/webp", "application/pdf", "text/plain"]);
}
