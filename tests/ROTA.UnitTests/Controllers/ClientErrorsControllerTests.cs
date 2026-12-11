using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using ROTA.Api.Controllers;
using ROTA.Application.Interfaces;
using ROTA.Application.Models;

namespace ROTA.UnitTests.Controllers;

public class ClientErrorsControllerTests
{
    private readonly Mock<IClientErrorStore> _store = new();
    private readonly Mock<ISubmissionRateLimiter> _limiter = new();
    private readonly Mock<IEmailNotificationService> _notify = new();

    private ClientErrorsController Build(bool allowed = true, bool alert = false)
    {
        _limiter.Setup(l => l.TryConsumeAsync("clienterror", Guid.Empty, It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(allowed);
        _store.Setup(s => s.RecordAsync(It.IsAny<ClientErrorReport>(), It.IsAny<CancellationToken>())).ReturnsAsync(alert);
        return new ClientErrorsController(_store.Object, _limiter.Object, _notify.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static ClientErrorRequest Req(string? message) => new("console", message, null, "0.5.1.0");

    [Fact]
    public async Task ANewFault_IsStored_AndTellsTheOwner()
    {
        (await Build(alert: true).Report(Req("boom"), default)).Should().BeOfType<AcceptedResult>();
        _notify.Verify(n => n.QueueAsync(It.Is<EmailPayload>(p => p.Subject.Contains("boom") && p.TriggeringPlayerId == null),
            null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AKnownFault_IsCounted_WithoutAnotherAlert()
    {
        (await Build().Report(Req("boom"), default)).Should().BeOfType<AcceptedResult>();
        _store.Verify(s => s.RecordAsync(It.IsAny<ClientErrorReport>(), It.IsAny<CancellationToken>()), Times.Once);
        _notify.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OverTheLimit_NothingIsStored()
    {
        var r = await Build(allowed: false).Report(Req("boom"), default);
        ((StatusCodeResult)r).StatusCode.Should().Be(429);
        _store.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Empty_IsRefused(string? message)
    {
        (await Build().Report(Req(message), default)).Should().BeOfType<BadRequestObjectResult>();
        _store.VerifyNoOtherCalls();
    }
}

public class ClientErrorReportTests
{
    private static ClientErrorReport Make(string message, string version = "0.5.1.0")
        => ClientErrorReport.Create("console", message, null, version, "Firefox")!;

    [Fact]
    public void EmailsTokensAndIds_AreBlanked()
    {
        var jwt = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0." + new string('a', 40);
        var m = Make($"failed for pat@example.com with {jwt} id 11111111-2222-3333-4444-555555555555").Message;
        m.Should().NotContain("pat@").And.NotContain("eyJ").And.NotContain("11111111-2222");
        m.Should().Contain("[email]").And.Contain("[token]").And.Contain("[id]");
    }

    [Fact]
    public void SameFault_DifferentNumbers_IsOneGroup()
        => Make("range reads out of bounds (srcEnd=16872 srcSize=16384)").Fingerprint
            .Should().Be(Make("range reads out of bounds (srcEnd=17400 srcSize=16384)").Fingerprint);

    [Fact]
    public void SameFault_NewVersion_IsANewGroup()
        => Make("boom").Fingerprint.Should().NotBe(Make("boom", "0.6.0").Fingerprint);

    [Fact]
    public void LongTextIsCut_AndOddFieldsFallBack()
    {
        var r = ClientErrorReport.Create("<script>", new string('x', 9000) + "\0", new string('y', 90000), "1; DROP", new string('z', 900))!;
        r.Message.Length.Should().Be(ClientErrorReport.MaxMessage);
        r.Stack!.Length.Should().Be(ClientErrorReport.MaxStack);
        r.Browser.Length.Should().Be(160);
        r.Kind.Should().Be("error");
        r.Version.Should().Be("unknown");
    }
}
