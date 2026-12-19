using System.Net;
using BoardGameCafe.Web.Infrastructure.Email;

namespace BoardGameCafe.Tests;

public class EmailTemplateRendererTests
{
    private readonly EmailTemplateRenderer _renderer = new();

    [Theory]
    [InlineData("reservation-created", "заявка")]
    [InlineData("reservation-confirmed", "потвърдена")]
    [InlineData("reservation-cancelled", "отменена")]
    public void Render_AllTemplates_ReturnsSubjectHtmlAndText(string templateKey, string wording)
    {
        var snapshot = TestEmailData.CreateSnapshot(
            reservationId: Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));

        var rendered = _renderer.Render(templateKey, 1, TestEmailData.SerializeSnapshot(snapshot));
        var decodedHtml = WebUtility.HtmlDecode(rendered.HtmlBody);

        Assert.Contains(wording, rendered.Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("00112233", rendered.Subject);
        Assert.False(string.IsNullOrWhiteSpace(rendered.HtmlBody));
        Assert.False(string.IsNullOrWhiteSpace(rendered.TextBody));
        Assert.Contains("Test Customer", decodedHtml);
        Assert.Contains("BoardGame Café", decodedHtml);
        Assert.Contains("T1", decodedHtml);
        Assert.Contains("Main Hall", decodedHtml);
        Assert.Contains("05.12.2026", decodedHtml);
        Assert.Contains("14:00", decodedHtml);
        Assert.Contains("16:00", rendered.TextBody);
        Assert.Contains("4", rendered.TextBody);
        Assert.Contains("Catan", decodedHtml);
        Assert.Contains("Catan", rendered.TextBody);
    }

    [Fact]
    public void Render_HtmlEncodesDynamicValues_WhileTextKeepsLiteralContent()
    {
        var snapshot = TestEmailData.CreateSnapshot(
            customerName: "<script>alert(\"x\")</script> & Co",
            gameTitle: "<b>Catan</b>");

        var rendered = _renderer.Render("reservation-created", 1, TestEmailData.SerializeSnapshot(snapshot));

        Assert.DoesNotContain("<script>", rendered.HtmlBody);
        Assert.DoesNotContain("<b>Catan</b>", rendered.HtmlBody);
        Assert.Contains("&lt;script&gt;", rendered.HtmlBody);
        Assert.Contains("&lt;b&gt;Catan&lt;/b&gt;", rendered.HtmlBody);
        Assert.Contains("&amp; Co", rendered.HtmlBody);
        Assert.Contains("<script>alert(\"x\")</script> & Co", rendered.TextBody);
        Assert.Contains("<b>Catan</b>", rendered.TextBody);
        Assert.DoesNotContain("<script>", rendered.Subject);
    }

    [Fact]
    public void Render_UsesBulgarianCultureAndVenueTimeZoneInWinter()
    {
        var snapshot = TestEmailData.CreateSnapshot();

        var rendered = _renderer.Render("reservation-confirmed", 1, TestEmailData.SerializeSnapshot(snapshot));

        Assert.Contains("05.12.2026 г.", rendered.HtmlBody);
        Assert.Contains("14:00", rendered.HtmlBody);
        Assert.Contains("16:00", rendered.HtmlBody);
        Assert.Contains("05.12.2026 г.", rendered.TextBody);
        Assert.Contains("14:00", rendered.TextBody);
        Assert.Contains("16:00", rendered.TextBody);
    }

    [Fact]
    public void Render_ConvertsUtcInstantsUsingSummerDaylightOffset()
    {
        var snapshot = TestEmailData.CreateSnapshot() with
        {
            StartAtUtc = new DateTime(2026, 7, 5, 11, 30, 0, DateTimeKind.Utc),
            EndAtUtc = new DateTime(2026, 7, 5, 13, 30, 0, DateTimeKind.Utc)
        };

        var rendered = _renderer.Render("reservation-created", 1, TestEmailData.SerializeSnapshot(snapshot));

        Assert.Contains("05.07.2026 г.", rendered.HtmlBody);
        Assert.Contains("14:30", rendered.HtmlBody);
        Assert.Contains("16:30", rendered.HtmlBody);
    }

    [Fact]
    public void Render_WithoutGame_OmitsGameLine()
    {
        var snapshot = TestEmailData.CreateSnapshot(gameTitle: null, isCopyGuaranteed: false);

        var rendered = _renderer.Render("reservation-created", 1, TestEmailData.SerializeSnapshot(snapshot));

        Assert.DoesNotContain("Игра:", rendered.HtmlBody);
        Assert.DoesNotContain("Игра:", rendered.TextBody);
        Assert.DoesNotContain("гарантиран", rendered.HtmlBody);
    }

    [Fact]
    public void Render_WithGuaranteedGame_ShowsGuarantee()
    {
        var snapshot = TestEmailData.CreateSnapshot(gameTitle: "Catan", isCopyGuaranteed: true);

        var rendered = _renderer.Render("reservation-created", 1, TestEmailData.SerializeSnapshot(snapshot));

        Assert.Contains("Игра:", rendered.HtmlBody);
        Assert.Contains("Catan", rendered.HtmlBody);
        Assert.Contains("гарантиран екземпляр", rendered.HtmlBody);
        Assert.DoesNotContain("не е гарантиран", rendered.HtmlBody);
        Assert.Contains("гарантиран екземпляр", rendered.TextBody);
    }

    [Fact]
    public void Render_WithNotGuaranteedGame_ShowsNotGuaranteed()
    {
        var snapshot = TestEmailData.CreateSnapshot(gameTitle: "Catan", isCopyGuaranteed: false);

        var rendered = _renderer.Render("reservation-created", 1, TestEmailData.SerializeSnapshot(snapshot));

        Assert.Contains("Игра:", rendered.HtmlBody);
        Assert.Contains("Catan", rendered.HtmlBody);
        Assert.Contains("екземплярът не е гарантиран", rendered.HtmlBody);
        Assert.Contains("екземплярът не е гарантиран", rendered.TextBody);
    }

    [Theory]
    [InlineData("reservation-unknown", 1)]
    [InlineData("reservation-created", 2)]
    [InlineData("", 1)]
    public void Render_MissingTemplateOrVersion_ThrowsPermanentTemplateError(string templateKey, int version)
    {
        var exception = Assert.Throws<EmailTemplateException>(
            () => _renderer.Render(templateKey, version, TestEmailData.SerializeSnapshot()));

        Assert.Equal("template-not-found", exception.Code);
    }

    [Fact]
    public void Render_InvalidTemplateData_ThrowsPermanentTemplateError()
    {
        var exception = Assert.Throws<EmailTemplateException>(
            () => _renderer.Render("reservation-created", 1, "{not-json"));

        Assert.Equal("template-data-invalid", exception.Code);
    }

    [Fact]
    public void Render_SameSnapshotAndVersion_IsDeterministic()
    {
        var snapshot = TestEmailData.CreateSnapshot();
        var json = TestEmailData.SerializeSnapshot(snapshot);

        var first = _renderer.Render("reservation-confirmed", 1, json);
        var second = _renderer.Render("reservation-confirmed", 1, json);

        Assert.Equal(first, second);
    }

    [Fact]
    public void Render_CreatedTemplate_DoesNotClaimReservationIsConfirmed()
    {
        var rendered = _renderer.Render(
            "reservation-created",
            1,
            TestEmailData.SerializeSnapshot(TestEmailData.CreateSnapshot()));

        Assert.Contains("очаква потвърждение", rendered.HtmlBody);
        Assert.Contains("очаква потвърждение", rendered.TextBody);
        Assert.DoesNotContain("е потвърдена", rendered.HtmlBody);
    }
}
