// Copied from Katalepsis Horizen.Ria.Tests/Features/ApiSerializationTests.cs at commit 9847e4f.
using System.Text.Json;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Features.Accounts;
using KatalepsisFT.Orbit.Features.Common;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using KatalepsisFT.Web.Orbit;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>
/// The UI tells "no value" from "missing" with <c>=== null</c>, so API responses must write null members. They used to be
/// dropped (the column convention), which made every free wallet read "Already linked to account #undefined".
/// </summary>
public class ApiSerializationTests
{
    private sealed class ProbeController : RiaApiControllerBase
    {
        public Task<IActionResult> Send<T>(IRequest<IRequestEvent> request) => SendAsync<T>(request, CancellationToken.None);
    }

    private static async Task<JsonElement> RespondWith<T>(T data)
    {
        ISender sender = Substitute.For<ISender>();
        sender.Send(Arg.Any<IRequest<IRequestEvent>>(), Arg.Any<CancellationToken>()).Returns(new ContentEvent<T>(data));
        var controller = new ProbeController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(sender).BuildServiceProvider() },
            },
        };

        IActionResult result = await controller.Send<T>(new GetAvailableWalletsQuery(null));

        return JsonDocument.Parse(result.ShouldBeOfType<ContentResult>().Content!).RootElement;
    }

    [Fact]
    public async Task A_free_wallet_is_returned_with_explicit_nulls()
    {
        var free = new AvailableWalletDto(7, "Bybit Demo", 11, "BybitDemo", "OffChain", null, null, true, true, false, true);

        JsonElement wallet = (await RespondWith(new List<AvailableWalletDto> { free }))[0];

        wallet.GetProperty("linkedToAccountId").ValueKind.ShouldBe(JsonValueKind.Null);
        wallet.GetProperty("inUseBy").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Responses_keep_the_module_convention()
    {
        var mode = new ModeDto(ExecutionMode.Testnet, null);
        var weights = new Dictionary<string, decimal> { ["BTC"] = 0.5m };

        JsonElement modeJson = await RespondWith(mode);
        JsonElement weightsJson = await RespondWith(weights);

        modeJson.GetProperty("mode").GetString().ShouldBe("Testnet");
        modeJson.GetProperty("pendingApproval").ValueKind.ShouldBe(JsonValueKind.Null);
        weightsJson.TryGetProperty("BTC", out _).ShouldBeTrue();
    }

    [Fact]
    public void The_column_convention_still_omits_nulls()
    {
        // Definition hashes are computed over RiaJson.Options output; it must not change.
        RiaJson.Serialize(new ModeDto(ExecutionMode.Paper, null)).ShouldNotContain("pendingApproval");
    }
}
