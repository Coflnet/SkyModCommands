using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.ModCommands.Services;

public class RecommendationServiceTests
{
    private Mock<IRecommendationApi> api;
    private RecommendationService service;
    private ListLogger<RecommendationService> logger;

    [SetUp]
    public void Setup()
    {
        api = new Mock<IRecommendationApi>();
        logger = new ListLogger<RecommendationService>();
        service = new RecommendationService(api.Object, logger);
    }

    [Test]
    public void OnlyVerifiedAccountsMayWrite()
    {
        RecommendationService.CanWrite(new SessionInfo { McName = "Ekwav", VerifiedMc = true }).Should().BeTrue();
        RecommendationService.CanWrite(new SessionInfo { McName = "Ekwav", VerifiedMc = false }).Should().BeFalse();
        RecommendationService.CanWrite(new SessionInfo { McName = "", VerifiedMc = true }).Should().BeFalse();
    }

    [Test]
    public async Task SnoozeSendsMinutesForAnItem()
    {
        RecommendationPreferenceUpdate sentBody = null;
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync("Ekwav", "forge", "forge:collect",
                It.IsAny<RecommendationPreferenceUpdate>(), 0, It.IsAny<CancellationToken>()))
            .Callback<string, string, string, RecommendationPreferenceUpdate, int, CancellationToken>((_, _, _, body, _, _) => sentBody = body)
            .ReturnsAsync(new RecommendationPreferences());

        await service.Snooze("Ekwav", "forge", "forge:collect", TimeSpan.FromHours(2));

        sentBody.SnoozeMinutes.Should().Be(120);
        sentBody.Disabled.Should().BeFalse();
    }

    [Test]
    public async Task DisableAKindUsesTheKindRoute()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindPutAsync("Ekwav", "kat", It.Is<RecommendationPreferenceUpdate>(u => u.Disabled),
                0, It.IsAny<CancellationToken>())).ReturnsAsync(new RecommendationPreferences()).Verifiable();

        await service.Disable("Ekwav", "kat");

        api.Verify();
    }

    [Test]
    public async Task SlowBackendsBecomeAFriendlyError()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PlayerState.Client.Client.ApiException(0, "Error calling RecommendationPlayerPlayerIdFocusGet: The operation was canceled."));

        var failing = () => service.GetFocus("Ekwav");

        (await failing.Should().ThrowAsync<CoflnetException>()).Which.Slug.Should().Be(RecommendationService.UnavailableSlug);
    }

    [Test]
    public async Task KindsAreCached()
    {
        api.Setup(a => a.RecommendationKindsGetAsync(0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<RecommendationKindInfo> { new() { Kind = "kat" } });

        await service.GetKinds();
        await service.GetKinds();

        api.Verify(a => a.RecommendationKindsGetAsync(0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task ServerErrorsAreAnOutageButClientErrorsKeepTheirType()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PlayerState.Client.Client.ApiException(503, "down"));
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PlayerState.Client.Client.ApiException(404, "unknown player"));

        var outage = () => service.GetPlan("Ekwav");
        var notFound = () => service.GetFocus("Ekwav");

        (await outage.Should().ThrowAsync<CoflnetException>()).Which.Slug.Should().Be(RecommendationService.UnavailableSlug);
        await notFound.Should().ThrowAsync<PlayerState.Client.Client.ApiException>();
    }

    [Test]
    public async Task AnOutageIsNotLoggedAsAWarningHereTheRefresherDoesThat()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PlayerState.Client.Client.ApiException(0, "refused"));

        var failing = () => service.GetPlan("Ekwav");
        await failing.Should().ThrowAsync<CoflnetException>();

        logger.Entries.Should().NotContain(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [Test]
    public async Task SnoozeUntilDerpySendsTheUntilBodyWithoutMinutes()
    {
        RecommendationPreferenceUpdate sentBody = null;
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync("Ekwav", "minion_collect", "minion_collect:until_derpy",
                It.IsAny<RecommendationPreferenceUpdate>(), 0, It.IsAny<CancellationToken>()))
            .Callback<string, string, string, RecommendationPreferenceUpdate, int, CancellationToken>((_, _, _, body, _, _) => sentBody = body)
            .ReturnsAsync(new RecommendationPreferences());

        await service.SnoozeUntilDerpy("Ekwav");

        sentBody.Until.Should().Be("derpy");
        sentBody.SnoozeMinutes.Should().BeNull();
        sentBody.Disabled.Should().BeFalse();
    }

    [Test]
    public async Task SnoozeUntilDerpySurfacesNoTermAsItsOwnError()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<RecommendationPreferenceUpdate>(), 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PlayerState.Client.Client.ApiException(409, "no term"));

        var failing = () => service.SnoozeUntilDerpy("Ekwav");

        (await failing.Should().ThrowAsync<CoflnetException>()).Which.Slug.Should().Be(RecommendationService.NoDerpyTermSlug);
    }

    [Test]
    public async Task SnoozeUntilDerpyHidesTheRawServerTextOfABadRequest()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<RecommendationPreferenceUpdate>(), 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PlayerState.Client.Client.ApiException(400, "\"invalid until\""));

        var failing = () => service.SnoozeUntilDerpy("Ekwav");

        var thrown = (await failing.Should().ThrowAsync<CoflnetException>()).Which;
        thrown.Slug.Should().Be(RecommendationService.PreferenceRejectedSlug);
        thrown.Message.Should().NotContain("invalid until");
    }
}
