using System.Globalization;
using BlueMail.Application.Common;
using BlueMail.Infrastructure.Localization;
using FluentAssertions;
using FluentValidation;
using MediatR;

namespace BlueMail.UnitTests.Conventions;

public class ValidationCodeTests
{
    public sealed record Sample(string Name, string Email, int Days, string Color, int? Unit) : IRequest<int>;

    private sealed class SampleValidator : AbstractValidator<Sample>
    {
        public SampleValidator()
        {
            RuleFor(x => x.Name).NotEmpty().MaximumLength(5);
            RuleFor(x => x.Email).EmailAddress();
            RuleFor(x => x.Days).InclusiveBetween(1, 10);
            RuleFor(x => x.Color).Must(c => c == "red").WithErrorCode("vacation_no_message");
            RuleFor(x => x.Unit).NotNull();
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("vi")]
    public async Task A_refused_field_has_a_reason_in_words(string language)
    {
        // BUG-644: rules without a code of their own gave the library's name ("NotEmptyValidator"), and no text exists for that.
        var behavior = new ValidationBehavior<Sample, int>([new SampleValidator()]);
        async Task<List<string>> Codes(Sample s) =>
            [.. (await FluentActions.Awaiting(() => behavior.Handle(s, _ => Task.FromResult(1), CancellationToken.None)).Should().ThrowAsync<ValidationFailedException>()).Which.Errors.Select(e => e.Code)];

        (await Codes(new("", "x", 0, "blue", null))).Should().Equal("required", "invalid_email", "invalid_format", "vacation_no_message", "required");
        (await Codes(new("far too long", "a@x.test", 1, "red", 1))).Should().Equal("too_long");
        foreach (var code in new[] { "required", "invalid_email", "invalid_format", "too_long" })
        {
            JsonStringLocalizerFactory.Get("error." + code, CultureInfo.GetCultureInfo(language)).Should().NotStartWith("error.");
        }
    }
}
