using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using KatalepsisFT.Application.Alerts;
using KatalepsisFT.Application.Audit;
using KatalepsisFT.Application.Auth;
using KatalepsisFT.Application.Connections;
using KatalepsisFT.Application.Screening;
using KatalepsisFT.Application.Structure;
using KatalepsisFT.Domain.Access;
using KatalepsisFT.Domain.Alerts;
using KatalepsisFT.Domain.Connections;
using KatalepsisFT.Domain.Funds;
using KatalepsisFT.Domain.Instruments;
using KatalepsisFT.Domain.Screening;
using KatalepsisFT.Persistence;
using KatalepsisFT.Web.Tests.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KatalepsisFT.Web.Tests.Screening;

/// <summary>OFAC's list as the test sets it.</summary>
internal sealed class FakeSanctionsList : ISanctionsListSource
{
    public List<ListedAddress> Listed { get; } = [];
    public ScreeningException? Failure { get; set; }

    /// <summary>Runs once, after the file has been sent and before the caller has it: what happens elsewhere during a slow download.</summary>
    public Func<Task>? DuringDownload { get; set; }

    public string Name => "OFAC SDN";

    public async Task<IReadOnlyList<ListedAddress>> LoadAsync(CancellationToken cancellationToken)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        List<ListedAddress> sent = Listed.ToList();
        if (DuringDownload is { } meanwhile)
        {
            DuringDownload = null;
            await meanwhile();
        }

        return sent;
    }
}

/// <summary>Public chains as the test sets them.</summary>
internal sealed class FakeChains : IChainReader
{
    public HashSet<string> OnChainList { get; } = [];
    public ScreeningException? ListFailure { get; set; }
    public Dictionary<string, TransferParties> Transfers { get; } = [];
    public ScreeningException? TransferFailure { get; set; }

    public Task<OnChainListAnswer> AskSanctionsListAsync(IReadOnlyCollection<string> addresses, CancellationToken cancellationToken) =>
        ListFailure is null ? Task.FromResult(new OnChainListAnswer("Ethereum", addresses.Select(a => a.ToLowerInvariant()).Where(OnChainList.Contains).ToHashSet())) : throw ListFailure;

    public Task<TransferParties?> ReadTransferAsync(ScreeningNetwork network, string hash, CancellationToken cancellationToken) =>
        TransferFailure is null ? Task.FromResult(Transfers.GetValueOrDefault(hash)) : throw TransferFailure;
}

public class ScreeningApiTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    private const string Lazarus = "0x098B716B8Aaf21512996dC57EB0615e2383E2f96";
    private const string Clean = "0xd8dA6BF26964aF9D7eEd9e03E53415D37aA96045";
    private const string ListedBitcoin = "1JPfVv5cWRLx1js9NWxg46dG2CGbeRz4th";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly FakeSanctionsList Ofac = new();
    private static readonly FakeChains Chains = new();
    private static readonly FakeVenue Wallet = new(Venue.EvmWallet, usesAddress: true);
    private static WebApplicationFactory<Program>? _app;

    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _app ??= database.CreateApp(services: services =>
        {
            foreach (ServiceDescriptor descriptor in services.Where(s => s.ServiceType == typeof(IVenueAdapter)).ToList())
            {
                services.Remove(descriptor);
            }

            services.AddSingleton<IVenueAdapter>(Wallet);
            services.AddSingleton<ISanctionsListSource>(Ofac);
            services.AddSingleton<IChainReader>(Chains);
        });
        Ofac.Failure = null;
        Ofac.DuringDownload = null;
        Ofac.Listed.Clear();
        Ofac.Listed.Add(new ListedAddress("ETH", Lazarus, "LAZARUS GROUP", 27307, "DPRK3"));
        Ofac.Listed.Add(new ListedAddress("XBT", ListedBitcoin, "HEBEI ATUN TRADING CO., LTD.", 32313, "ILLICIT-DRUGS-EO14059"));
        Chains.ListFailure = null;
        Chains.TransferFailure = null;
        Chains.OnChainList.Clear();
        Chains.OnChainList.Add(Lazarus.ToLowerInvariant());
        Chains.Transfers.Clear();
        // The stored copy starts again too: a list an earlier test made longer would make this one look implausibly short,
        // and checks an earlier test left would be run again when this one changes the list.
        using (IServiceScope scope = _app.Services.CreateScope())
        {
            FtDbContext stored = scope.ServiceProvider.GetRequiredService<FtDbContext>();
            await stored.ScreeningChecks.ExecuteDeleteAsync();
            await stored.SanctionedAddresses.ExecuteDeleteAsync();
            await stored.SanctionsLists.ExecuteDeleteAsync();
        }

        (await ReloadListAsync()).Loaded.Should().BeTrue();
        await RescreenAsync();
        _admin = await SignInAsync(Roles.Admin);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Brings the stored copy of the list in step with what the test says OFAC publishes, as the worker does once a day.</summary>
    private static async Task<ListRefresh> ReloadListAsync()
    {
        using IServiceScope scope = _app!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SanctionsListStore>().RefreshAsync(CancellationToken.None);
    }

    /// <summary>Runs again the stored checks that involve an address listed since, as the worker does every round.</summary>
    private static async Task<(int Found, int Again, int Failed)?> RescreenAsync()
    {
        using IServiceScope scope = _app!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ListChangeRescreening>().RunAsync(CancellationToken.None);
    }

    private static async Task<bool> PendingAsync()
    {
        using IServiceScope scope = _app!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SanctionsListStore>().PendingAsync(ListChangeRescreening.Settle, CancellationToken.None) is not null;
    }

    /// <summary>Makes everything stored about the list and about checks waiting to be run again this much older, as if the time had passed.</summary>
    private static async Task AgeAsync(TimeSpan by)
    {
        using IServiceScope scope = _app!.Services.CreateScope();
        FtDbContext stored = scope.ServiceProvider.GetRequiredService<FtDbContext>();
        foreach (SanctionedAddress address in await stored.SanctionedAddresses.ToListAsync())
        {
            address.FirstSeenAt -= by;
        }

        foreach (SanctionsList list in await stored.SanctionsLists.Where(l => l.RecheckedThrough != null).ToListAsync())
        {
            list.RecheckedThrough -= by;
        }

        foreach (ScreeningCheck check in await stored.ScreeningChecks.Where(c => c.RescreenSince != null).ToListAsync())
        {
            check.RescreenSince -= by;
        }

        await stored.SaveChangesAsync();
    }

    private async Task<HttpClient> SignInAsync(string role)
    {
        string email = await database.AddUserAsync(_app!, role);
        HttpClient client = TestDatabase.CreateClient(_app!);
        await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, TestDatabase.Password, false));
        return client;
    }

    private async Task<T> Get<T>(string url) => (await _admin.GetFromJsonAsync<T>(url, Json))!;

    private async Task<(int FundId, int ManagerId)> NewFundAsync()
    {
        NewFundRequest request = new($"Fund {Guid.NewGuid():N}", null, [new NewSleeveRequest("Directional", MandateType.Directional, [new NewManagerRequest("Alpha Desk", 1_000_000m)])]);
        HttpResponseMessage response = await _admin.PostAsJsonAsync("/api/funds", request, Json);
        int fundId = (await response.Content.ReadFromJsonAsync<FundCreatedDto>(Json))!.Id;
        return (fundId, (await Get<ConnectionsDto>($"/api/funds/{fundId}/connections")).Managers.Single().Id);
    }

    private async Task<ScreeningCheckDto> CheckAsync(int fundId, string input)
    {
        HttpResponseMessage response = await _admin.PostAsJsonAsync($"/api/funds/{fundId}/screenings", new ScreeningRequest(input), Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ScreeningCheckDto>(Json))!;
    }

    private async Task<ScreeningCheckDto> ActAsync(long checkId, string action, object? body = null)
    {
        HttpResponseMessage response = await _admin.PostAsJsonAsync($"/api/screenings/{checkId}/{action}", body ?? new { }, Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ScreeningCheckDto>(Json))!;
    }

    private async Task<List<AlertDto>> ScreeningAlertsAsync(int fundId) =>
        (await Get<AlertListDto>($"/api/funds/{fundId}/alerts")).Alerts.Where(a => a.Metric == AlertMetric.FlaggedChecksWaitingForReview).ToList();

    [Fact]
    public async Task ListedAddress_IsFlagged_WhateverCaseItIsTypedIn_AndNamesWhoListedIt()
    {
        (int fundId, _) = await NewFundAsync();

        ScreeningCheckDto check = await CheckAsync(fundId, $"  {Lazarus.ToLowerInvariant()} ");
        ScreeningPageDto page = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");

        check.State.Should().Be(ScreeningState.Flagged);
        check.Sanctioned.Should().BeTrue();
        check.Risk.Should().Be(ScreeningRisk.Severe);
        check.Review.Should().Be(ReviewState.Open);
        check.Kind.Should().Be(ScreeningKind.Address);
        check.Network.Should().Be(ScreeningNetwork.Evm);
        check.Summary.Should().Be("Listed by OFAC: LAZARUS GROUP (programme DPRK3).");
        check.Findings.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Entity = "LAZARUS GROUP", Source = "OFAC SDN list", Program = "DPRK3", Direct = true });
        check.Sources.Select(s => s.Name).Should().Equal("OFAC SDN list", "On-chain sanctions list (Ethereum)");
        check.Automatic.Should().BeFalse();
        check.Actions.Should().ContainSingle(a => a.Kind == ScreeningActionKind.Checked && a.UserName == "Test User");
        page.Provider.Should().BeEquivalentTo(new { Name = "Sanctions lists", IsSandbox = false, TracesFunds = false });
        page.Provider.Sources[0].Note.Should().Be("2 addresses");
        page.Counts.Should().Be(new ScreeningCountsDto(1, 1, 1, 0));
        page.Checks.Should().ContainSingle(c => c.Id == check.Id);
    }

    [Fact]
    public async Task FlaggedChecks_RaiseOneCriticalAlert_ThatClosesOnceEachIsClearedWithAReasonOrEscalated_AndAllOfItIsAudited()
    {
        (int fundId, _) = await NewFundAsync();

        ScreeningCheckDto first = await CheckAsync(fundId, Lazarus);
        List<AlertDto> afterFirst = await ScreeningAlertsAsync(fundId);
        ScreeningCheckDto second = await CheckAsync(fundId, ListedBitcoin);
        List<AlertDto> afterSecond = await ScreeningAlertsAsync(fundId);
        HttpResponseMessage withoutReason = await _admin.PostAsJsonAsync($"/api/screenings/{first.Id}/clear", new NoteRequest(" "), Json);
        ScreeningCheckDto cleared = await ActAsync(first.Id, "clear", new NoteRequest("Typed in to see the screen work; the fund has never dealt with it."));
        List<AlertDto> afterClearing = await ScreeningAlertsAsync(fundId);
        ScreeningCheckDto escalated = await ActAsync(second.Id, "escalate", new NoteRequest("Sent to the compliance officer."));
        List<AlertDto> afterEscalating = await ScreeningAlertsAsync(fundId);
        HttpResponseMessage twice = await _admin.PostAsJsonAsync($"/api/screenings/{first.Id}/escalate", new NoteRequest(null), Json);
        AuditListDto audit = await Get<AuditListDto>($"/api/audit?fundId={fundId}");

        afterFirst.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Severity = AlertSeverity.Critical, Value = 1m, Description = "Flagged screening checks waiting for review is 1, above 0" });
        afterSecond.Should().ContainSingle().Which.Value.Should().Be(2m);
        withoutReason.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        cleared.Review.Should().Be(ReviewState.Cleared);
        cleared.State.Should().Be(ScreeningState.Flagged, "clearing is a decision about the flag, not a different result");
        cleared.ReviewedBy.Should().Be("Test User");
        cleared.Actions.Last().Should().BeEquivalentTo(new { Kind = ScreeningActionKind.Cleared, Note = "Typed in to see the screen work; the fund has never dealt with it." });
        afterClearing.Should().ContainSingle().Which.Value.Should().Be(1m);
        escalated.Review.Should().Be(ReviewState.Escalated);
        afterEscalating.Should().BeEmpty();
        twice.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await twice.Content.ReadFromJsonAsync<ErrorResponse>(Json))!.Message.Should().Be("This check has already been cleared by Test User.");
        audit.Entries.Select(e => e.Action).Should().Contain(["Screening check run", "Screening flag cleared", "Screening flag escalated"]);
        audit.Entries.Single(e => e.Action == "Screening flag cleared").Subject.Should().Be($"Screening check {first.Id}: address {Lazarus}");
        audit.Entries.Where(e => e.Action == "Screening check run").Should().Contain(e => e.Detail!.Contains(ListedBitcoin));
    }

    [Fact]
    public async Task AddressOnNoList_IsNotListed_AndNeedsNoReview()
    {
        (int fundId, _) = await NewFundAsync();

        ScreeningCheckDto check = await CheckAsync(fundId, Clean);
        HttpResponseMessage review = await _admin.PostAsJsonAsync($"/api/screenings/{check.Id}/clear", new NoteRequest("Nothing to clear."), Json);

        check.State.Should().Be(ScreeningState.Clear);
        check.Review.Should().Be(ReviewState.NotNeeded);
        check.Risk.Should().BeNull();
        check.Summary.Should().Be("Not on OFAC's SDN list or the on-chain sanctions list.");
        check.Findings.Should().BeEmpty();
        review.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ScreeningAlertsAsync(fundId)).Should().BeEmpty();
    }

    [Fact]
    public async Task AddressOnlyTheOnChainListNames_IsFlagged_AndWhenThatListCannotBeAsked_TheAnswerSaysSo()
    {
        (int fundId, _) = await NewFundAsync();
        const string onChainOnly = "0x00000000000000000000000000000000000000b1";
        Chains.OnChainList.Add(onChainOnly);

        ScreeningCheckDto flagged = await CheckAsync(fundId, onChainOnly);
        Chains.ListFailure = new ScreeningException("Ethereum did not answer.");
        ScreeningCheckDto withoutChain = await CheckAsync(fundId, Clean);
        ScreeningCheckDto listedWithoutChain = await CheckAsync(fundId, Lazarus);

        flagged.State.Should().Be(ScreeningState.Flagged);
        flagged.Summary.Should().Be("Named by the on-chain sanctions list.");
        flagged.Findings.Should().ContainSingle().Which.Source.Should().Be("On-chain sanctions list");
        // OFAC's own list was checked; the answer stands and names the source that is missing.
        withoutChain.State.Should().Be(ScreeningState.Clear);
        withoutChain.Summary.Should().Be("Not on OFAC's SDN list (the on-chain sanctions list could not be asked this time).");
        withoutChain.Sources.Should().Contain(s => s.Name == "On-chain sanctions list" && s.AsOf == null && s.Note!.Contains("Ethereum did not answer."));
        listedWithoutChain.State.Should().Be(ScreeningState.Flagged);
    }

    [Fact]
    public async Task WhenTheListCannotBeLoaded_TheCheckIsKeptAsCouldNotScreen_NeverAsClear_AndCanBeRunAgain()
    {
        (int fundId, _) = await NewFundAsync();
        using (IServiceScope scope = _app!.Services.CreateScope())
        {
            // As on a system where the list has never been loaded.
            FtDbContext context = scope.ServiceProvider.GetRequiredService<FtDbContext>();
            await context.SanctionedAddresses.ExecuteDeleteAsync();
            await context.SanctionsLists.ExecuteDeleteAsync();
        }

        Ofac.Failure = new ScreeningException("OFAC did not answer.");

        ScreeningCheckDto failed = await CheckAsync(fundId, Lazarus);
        ScreeningPageDto page = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");
        Ofac.Failure = null;
        using (IServiceScope scope = _app!.Services.CreateScope())
        {
            // The publisher is left alone for a few minutes after a failure; the test does not wait for that.
            await scope.ServiceProvider.GetRequiredService<FtDbContext>().SanctionsLists.ExecuteUpdateAsync(l => l.SetProperty(x => x.AttemptedAt, DateTimeOffset.UtcNow.AddHours(-1)));
        }

        ScreeningCheckDto again = await ActAsync(failed.Id, "again");

        failed.State.Should().Be(ScreeningState.CouldNotScreen);
        failed.Review.Should().Be(ReviewState.NotNeeded);
        failed.Summary.Should().Be("The OFAC SDN list could not be loaded: OFAC did not answer.");
        page.Counts.Should().Be(new ScreeningCountsDto(1, 0, 0, 1));
        page.Provider.Sources[0].Note.Should().Be("Could not be loaded: OFAC did not answer.");
        again.State.Should().Be(ScreeningState.Flagged, "the list was loaded on demand and names the address");
        again.Review.Should().Be(ReviewState.Open);
        (await ScreeningAlertsAsync(fundId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Transfer_IsFlaggedWhenAnyAddressInItIsListed_AndSaysWhichOne()
    {
        (int fundId, _) = await NewFundAsync();
        string hash = "0x" + new string('a', 64);
        string cleanHash = "0x" + new string('b', 64);
        Chains.Transfers[hash] = new TransferParties(
            ScreeningNetwork.Evm,
            "Arbitrum",
            [new TransferParty(Clean.ToLowerInvariant(), "Sender, Token sender"), new TransferParty("0xdac17f958d2ee523a2206206994597c13d831ec7", "Recipient"), new TransferParty(Lazarus.ToLowerInvariant(), "Token recipient")],
            true
        );
        Chains.Transfers[cleanHash] = new TransferParties(ScreeningNetwork.Evm, "Ethereum", [new TransferParty(Clean.ToLowerInvariant(), "Sender"), new TransferParty("0xdac17f958d2ee523a2206206994597c13d831ec7", "Recipient")], true);

        ScreeningCheckDto flagged = await CheckAsync(fundId, hash.ToUpperInvariant().Replace("0X", "0x"));
        ScreeningCheckDto clear = await CheckAsync(fundId, cleanHash);

        flagged.Kind.Should().Be(ScreeningKind.Transfer);
        flagged.Chain.Should().Be("Arbitrum");
        flagged.State.Should().Be(ScreeningState.Flagged);
        flagged.Summary.Should().Be("1 of the 3 addresses in this transfer is on a sanctions list. Listed by OFAC: LAZARUS GROUP (programme DPRK3).");
        flagged.Parties.Should().Equal(
            new ScreeningParty(Clean.ToLowerInvariant(), "Sender, Token sender", false),
            new ScreeningParty("0xdac17f958d2ee523a2206206994597c13d831ec7", "Recipient", false),
            new ScreeningParty(Lazarus.ToLowerInvariant(), "Token recipient", true)
        );
        clear.State.Should().Be(ScreeningState.Clear);
        clear.Summary.Should().Be("None of the 2 addresses in this transfer is on OFAC's SDN list or the on-chain sanctions list.");
    }

    [Fact]
    public async Task Transfer_ThatNoChainKnows_IsRefusedAndNotKept_AndOneNotReadCompletely_CouldNotBeScreened()
    {
        (int fundId, _) = await NewFundAsync();
        string partly = new('c', 64);
        Chains.Transfers[partly] = new TransferParties(ScreeningNetwork.Tron, "Tron", [new TransferParty("TKHuVq1oKVruCGLvqVexFs6dawKv6fQgFs", "Sender")], false);

        HttpResponseMessage unknown = await _admin.PostAsJsonAsync($"/api/funds/{fundId}/screenings", new ScreeningRequest("0x" + new string('d', 64)), Json);
        HttpResponseMessage solana = await _admin.PostAsJsonAsync($"/api/funds/{fundId}/screenings", new ScreeningRequest(new string('5', 88)), Json);
        ScreeningCheckDto incomplete = await CheckAsync(fundId, partly);
        Chains.TransferFailure = new ScreeningException("3 chains could not be asked.");
        ScreeningCheckDto unreachable = await CheckAsync(fundId, "0x" + new string('e', 64));
        ScreeningPageDto page = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");

        unknown.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await unknown.Content.ReadFromJsonAsync<ErrorResponse>(Json))!.Message.Should().Be("No transaction with this hash was found on Ethereum or the other chains that are read.");
        solana.StatusCode.Should().Be(HttpStatusCode.Conflict);
        incomplete.State.Should().Be(ScreeningState.CouldNotScreen);
        incomplete.Summary.Should().StartWith("This transfer touches more addresses than are read");
        unreachable.State.Should().Be(ScreeningState.CouldNotScreen);
        unreachable.Summary.Should().Be("3 chains could not be asked.");
        page.Counts.Should().Be(new ScreeningCountsDto(2, 0, 0, 2));
    }

    [Fact]
    public async Task WhatIsNeitherAnAddressNorAHash_IsRefused_AndAViewerCanReadButNotCheckOrDecide()
    {
        (int fundId, _) = await NewFundAsync();
        ScreeningCheckDto check = await CheckAsync(fundId, Lazarus);
        HttpClient viewer = await SignInAsync(Roles.Viewer);

        HttpResponseMessage nonsense = await _admin.PostAsJsonAsync($"/api/funds/{fundId}/screenings", new ScreeningRequest("not an address"), Json);
        HttpResponseMessage empty = await _admin.PostAsJsonAsync($"/api/funds/{fundId}/screenings", new ScreeningRequest(""), Json);
        HttpResponseMessage noFund = await _admin.PostAsJsonAsync("/api/funds/999999/screenings", new ScreeningRequest(Clean), Json);

        nonsense.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await nonsense.Content.ReadFromJsonAsync<ErrorResponse>(Json))!.Message.Should().Be("This is neither an address nor a transaction hash.");
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        noFund.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await viewer.GetAsync($"/api/funds/{fundId}/screenings")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await viewer.PostAsJsonAsync($"/api/funds/{fundId}/screenings", new ScreeningRequest(Clean), Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsJsonAsync($"/api/screenings/{check.Id}/clear", new NoteRequest("Fine."), Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsJsonAsync($"/api/screenings/{check.Id}/again", new { }, Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Review_CanBeOwnedAndCommentedOn_AndEveryStepIsInTheHistory()
    {
        (int fundId, _) = await NewFundAsync();
        ScreeningCheckDto check = await CheckAsync(fundId, Lazarus);
        int me = (await Get<List<KatalepsisFT.Web.Alerts.AssigneeDto>>("/api/alerts/assignees")).First().Id;

        ScreeningCheckDto assigned = await ActAsync(check.Id, "assign", new AssignRequest(me));
        ScreeningCheckDto commented = await ActAsync(check.Id, "comment", new NoteRequest("Asked the manager where this address came from."));
        HttpResponseMessage nobody = await _admin.PostAsJsonAsync($"/api/screenings/{check.Id}/assign", new AssignRequest(987654), Json);
        HttpResponseMessage noComment = await _admin.PostAsJsonAsync($"/api/screenings/{check.Id}/comment", new NoteRequest(""), Json);

        assigned.AssigneeUserId.Should().Be(me);
        commented.Actions.Select(a => a.Kind).Should().Equal(ScreeningActionKind.Checked, ScreeningActionKind.Assigned, ScreeningActionKind.Commented);
        commented.Review.Should().Be(ReviewState.Open);
        nobody.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        noComment.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AnAdmin_CanDeleteACheck_WithItsHistory_AndTheAuditTrailKeepsWhatItWas()
    {
        (int fundId, _) = await NewFundAsync();
        ScreeningCheckDto kept = await CheckAsync(fundId, Clean);
        ScreeningCheckDto flagged = await CheckAsync(fundId, Lazarus);
        await ActAsync(flagged.Id, "comment", new NoteRequest("Typed in to try the screen."));
        await ActAsync(flagged.Id, "clear", new NoteRequest("A test."));

        HttpResponseMessage deleted = await _admin.DeleteAsync($"/api/screenings/{flagged.Id}");
        HttpResponseMessage twice = await _admin.DeleteAsync($"/api/screenings/{flagged.Id}");
        ScreeningPageDto page = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");
        AuditListDto audit = await Get<AuditListDto>($"/api/audit?fundId={fundId}");

        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
        twice.StatusCode.Should().Be(HttpStatusCode.NotFound);
        page.Counts.Should().Be(new ScreeningCountsDto(1, 0, 0, 0));
        page.Checks.Should().ContainSingle().Which.Id.Should().Be(kept.Id);
        using (IServiceScope scope = _app!.Services.CreateScope())
        {
            FtDbContext stored = scope.ServiceProvider.GetRequiredService<FtDbContext>();
            (await stored.ScreeningChecks.AnyAsync(c => c.Id == flagged.Id)).Should().BeFalse();
            (await stored.ScreeningActions.AnyAsync(a => a.CheckId == flagged.Id)).Should().BeFalse("the history of a deleted check goes with it");
            (await stored.ScreeningActions.AnyAsync(a => a.CheckId == kept.Id)).Should().BeTrue();
        }

        AuditEntryDto line = audit.Entries.Single(e => e.Action == "Screening check deleted");
        line.Subject.Should().Be($"Screening check {flagged.Id}: address {Lazarus}");
        line.Detail.Should().StartWith("Was flagged, cleared by Test User: Listed by OFAC: LAZARUS GROUP (programme DPRK3). Checked ").And.EndWith(" UTC, asked for by Test User.");
    }

    [Fact]
    public async Task DeletingAFlagThatWaitsForReview_TakesItOutOfTheAlert_AndTheAuditTrailSaysItWasNotReviewed()
    {
        (int fundId, _) = await NewFundAsync();
        ScreeningCheckDto first = await CheckAsync(fundId, Lazarus);
        ScreeningCheckDto second = await CheckAsync(fundId, ListedBitcoin);
        ScreeningCheckDto clear = await CheckAsync(fundId, Clean);
        List<AlertDto> before = await ScreeningAlertsAsync(fundId);

        HttpStatusCode firstGone = (await _admin.DeleteAsync($"/api/screenings/{first.Id}")).StatusCode;
        List<AlertDto> afterOne = await ScreeningAlertsAsync(fundId);
        HttpStatusCode clearGone = (await _admin.DeleteAsync($"/api/screenings/{clear.Id}")).StatusCode;
        List<AlertDto> afterTheClearOne = await ScreeningAlertsAsync(fundId);
        HttpStatusCode secondGone = (await _admin.DeleteAsync($"/api/screenings/{second.Id}")).StatusCode;
        List<AlertDto> afterBoth = await ScreeningAlertsAsync(fundId);
        ScreeningPageDto page = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");
        AuditListDto audit = await Get<AuditListDto>($"/api/audit?fundId={fundId}");

        before.Should().ContainSingle().Which.Value.Should().Be(2m);
        new[] { firstGone, clearGone, secondGone }.Should().OnlyContain(status => status == HttpStatusCode.NoContent);
        afterOne.Should().ContainSingle().Which.Value.Should().Be(1m);
        afterTheClearOne.Should().ContainSingle().Which.Value.Should().Be(1m);
        afterBoth.Should().BeEmpty();
        page.Counts.Should().Be(new ScreeningCountsDto(0, 0, 0, 0));
        page.Checks.Should().BeEmpty();
        List<AuditEntryDto> lines = audit.Entries.Where(e => e.Action == "Screening check deleted").ToList();
        lines.Should().HaveCount(3);
        lines.Single(e => e.Subject == $"Screening check {first.Id}: address {Lazarus}").Detail.Should().StartWith("Was flagged, not yet reviewed: Listed by OFAC: LAZARUS GROUP");
        lines.Single(e => e.Subject == $"Screening check {clear.Id}: address {Clean}").Detail.Should().StartWith("Was clear: ");
    }

    [Fact]
    public async Task OnlyAnAdminDeletes_AndAConnectedWalletsCheckStaysUntilTheWalletIsRemoved()
    {
        (int fundId, int managerId) = await NewFundAsync();
        ScreeningCheckDto typed = await CheckAsync(fundId, Clean);
        ConnectionDto wallet = await AddWalletAsync(managerId, Lazarus);
        long walletCheck = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single(c => c.ConnectionId == wallet.Id).Id;
        HttpClient viewer = await SignInAsync(Roles.Viewer);
        HttpClient trader = await SignInAsync(Roles.Trader);

        HttpStatusCode byViewer = (await viewer.DeleteAsync($"/api/screenings/{typed.Id}")).StatusCode;
        HttpStatusCode byTrader = (await trader.DeleteAsync($"/api/screenings/{typed.Id}")).StatusCode;
        HttpStatusCode unknown = (await _admin.DeleteAsync("/api/screenings/999999999")).StatusCode;
        HttpResponseMessage whileConnected = await _admin.DeleteAsync($"/api/screenings/{walletCheck}");
        ScreeningPageDto untouched = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");
        List<AlertDto> alertWhileConnected = await ScreeningAlertsAsync(fundId);
        HttpResponseMessage disconnected = await _admin.DeleteAsync($"/api/connections/{wallet.Id}");
        HttpStatusCode afterDisconnecting = (await _admin.DeleteAsync($"/api/screenings/{walletCheck}")).StatusCode;
        ScreeningPageDto page = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");
        AuditListDto audit = await Get<AuditListDto>($"/api/audit?fundId={fundId}");

        byViewer.Should().Be(HttpStatusCode.Forbidden);
        byTrader.Should().Be(HttpStatusCode.Forbidden);
        unknown.Should().Be(HttpStatusCode.NotFound);
        whileConnected.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await whileConnected.Content.ReadFromJsonAsync<ErrorResponse>(Json))!.Message.Should().Be(ScreeningService.WalletCheckStays);
        untouched.Checks.Select(c => c.Id).Should().BeEquivalentTo([typed.Id, walletCheck]);
        alertWhileConnected.Should().ContainSingle();
        disconnected.IsSuccessStatusCode.Should().BeTrue(await disconnected.Content.ReadAsStringAsync());
        afterDisconnecting.Should().Be(HttpStatusCode.NoContent);
        page.Checks.Should().ContainSingle().Which.Id.Should().Be(typed.Id);
        (await ScreeningAlertsAsync(fundId)).Should().BeEmpty();
        audit.Entries.Where(e => e.Action == "Screening check deleted").Should().ContainSingle().Which.Detail.Should().Contain("made automatically");
    }

    private async Task<ConnectionDto> AddWalletAsync(int managerId, string address)
    {
        Wallet.SnapshotsByKey[address] = new VenueSnapshot(DateTimeOffset.UtcNow, [new VenuePosition(InstrumentType.Cash, "USDC", 1_000m, 1m)], 1_000m);
        HttpResponseMessage response = await _admin.PostAsJsonAsync("/api/connections", new AddConnectionRequest(managerId, Venue.EvmWallet, "Treasury", address, null, null), Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ConnectionDto>(Json))!;
    }

    [Fact]
    public async Task ConnectingAWallet_ScreensItsAddressAtOnce_AndAListedOneRaisesTheAlert()
    {
        (int fundId, int managerId) = await NewFundAsync();

        ConnectionDto clean = await AddWalletAsync(managerId, Clean);
        ConnectionDto listed = await AddWalletAsync(managerId, Lazarus);
        ScreeningPageDto page = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");
        ConnectionsDto connections = await Get<ConnectionsDto>($"/api/funds/{fundId}/connections");

        clean.Screening!.State.Should().Be(ScreeningState.Clear);
        listed.State.Should().Be(ConnectionState.Live, "a flag is for a person to decide about; it does not undo the connection");
        listed.Screening!.State.Should().Be(ScreeningState.Flagged);
        listed.Screening.Review.Should().Be(ReviewState.Open);
        connections.Connections.Select(c => c.Screening!.State).Should().Equal(ScreeningState.Clear, ScreeningState.Flagged);
        page.Checks.Should().HaveCount(2).And.OnlyContain(c => c.Automatic && c.Subject == "Alpha Desk / Treasury" && c.RequestedBy == null);
        page.Checks.Single(c => c.State == ScreeningState.Flagged).ConnectionId.Should().Be(listed.Id);
        (await ScreeningAlertsAsync(fundId)).Should().ContainSingle();
    }

    [Fact]
    public async Task AWallet_IsDueAgainADayAfterItsCheck_AndTheDailyCheckUpdatesTheSameRecordWithoutFillingItsHistory()
    {
        (int fundId, int managerId) = await NewFundAsync();
        ConnectionDto wallet = await AddWalletAsync(managerId, "0x00000000000000000000000000000000000000e3");
        List<int> dueAtOnce;
        List<int> dueLater;
        using (IServiceScope scope = _app!.Services.CreateScope())
        {
            dueAtOnce = await scope.ServiceProvider.GetRequiredService<ScreeningService>().DueWalletsAsync(CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<FtDbContext>().ScreeningChecks.Where(c => c.ConnectionId == wallet.Id).ExecuteUpdateAsync(c => c.SetProperty(x => x.CheckedAt, DateTimeOffset.UtcNow.AddHours(-25)));
            dueLater = await scope.ServiceProvider.GetRequiredService<ScreeningService>().DueWalletsAsync(CancellationToken.None);
        }

        using (IServiceScope scope = _app!.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ScreeningService>().ScreenConnectionAsync(wallet.Id, CancellationToken.None);
        }

        ScreeningCheckDto check = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single();
        // Removing the connection keeps the record of what was checked.
        (await _admin.DeleteAsync($"/api/connections/{wallet.Id}")).EnsureSuccessStatusCode();
        ScreeningCheckDto kept = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single();

        dueAtOnce.Should().NotContain(wallet.Id);
        dueLater.Should().Contain(wallet.Id);
        check.Id.Should().Be(wallet.Screening!.CheckId);
        check.CheckedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        check.Actions.Should().ContainSingle("the same result again is not news");
        kept.Id.Should().Be(check.Id);
        kept.ConnectionId.Should().BeNull();
    }

    [Fact]
    public async Task ConnectingAWallet_WhenScreeningFails_StillConnects_AndShowsItWasNotScreened()
    {
        (_, int managerId) = await NewFundAsync();
        Chains.ListFailure = new ScreeningException("Ethereum did not answer.");
        using (IServiceScope scope = _app!.Services.CreateScope())
        {
            FtDbContext context = scope.ServiceProvider.GetRequiredService<FtDbContext>();
            await context.SanctionedAddresses.ExecuteDeleteAsync();
            await context.SanctionsLists.ExecuteDeleteAsync();
        }

        Ofac.Failure = new ScreeningException("OFAC did not answer.");

        ConnectionDto wallet = await AddWalletAsync(managerId, "0x00000000000000000000000000000000000000c7");

        wallet.State.Should().Be(ConnectionState.Live);
        wallet.Screening!.State.Should().Be(ScreeningState.CouldNotScreen);
    }

    [Fact]
    public async Task AnAddressListedAfterItWasChecked_IsFoundWhenTheListIsLoadedAgain_AndAFlagIsNeverLostToAFailedRecheck()
    {
        (int fundId, int managerId) = await NewFundAsync();
        const string later = "0x00000000000000000000000000000000000000d9";
        string hash = "0x" + new string('f', 64);
        Chains.Transfers[hash] = new TransferParties(ScreeningNetwork.Evm, "Ethereum", [new TransferParty(Clean.ToLowerInvariant(), "Sender"), new TransferParty(later, "Recipient")], true);
        ScreeningCheckDto address = await CheckAsync(fundId, later);
        ScreeningCheckDto transfer = await CheckAsync(fundId, hash);
        ConnectionDto wallet = await AddWalletAsync(managerId, later);
        ScreeningCheckDto untouched = await CheckAsync(fundId, Clean);

        // OFAC lists the address; the next daily load sees it.
        Ofac.Listed.Add(new ListedAddress("ETH", later.ToUpperInvariant().Replace("0X", "0x"), "LATER LISTED LTD", 60001, "CYBER2"));
        ListRefresh refresh = await ReloadListAsync();
        (int Found, int Again, int Failed)? rescreened = await RescreenAsync();
        (int Found, int Again, int Failed)? nothingLeft = await RescreenAsync();

        ScreeningPageDto page = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");
        // Later still, the sources fail. What is flagged stays flagged.
        Ofac.Failure = new ScreeningException("OFAC did not answer.");
        using (IServiceScope scope = _app!.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<FtDbContext>().SanctionsLists.ExecuteUpdateAsync(l => l.SetProperty(x => x.LoadedAt, DateTimeOffset.UtcNow.AddDays(-30)).SetProperty(x => x.AttemptedAt, DateTimeOffset.UtcNow.AddDays(-1)));
        }

        ScreeningCheckDto failedRecheck = await ActAsync(address.Id, "again");

        address.State.Should().Be(ScreeningState.Clear);
        transfer.State.Should().Be(ScreeningState.Clear);
        wallet.Screening!.State.Should().Be(ScreeningState.Clear);
        refresh.NewKeys.Should().Equal(later);
        rescreened.Should().Be((3, 3, 0));
        nothingLeft.Should().BeNull();
        page.Checks.Where(c => c.Id != untouched.Id).Should().OnlyContain(c => c.State == ScreeningState.Flagged && c.Review == ReviewState.Open);
        page.Checks.Single(c => c.Id == address.Id).Actions.Last().Should().BeEquivalentTo(new { Kind = ScreeningActionKind.ResultChanged, UserName = (string?)null, Note = "Listed by OFAC: LATER LISTED LTD (programme CYBER2)." });
        page.Checks.Single(c => c.Id == untouched.Id).State.Should().Be(ScreeningState.Clear);
        (await ScreeningAlertsAsync(fundId)).Should().ContainSingle().Which.Value.Should().Be(3m);
        failedRecheck.State.Should().Be(ScreeningState.Flagged);
        failedRecheck.Actions.Last().Note.Should().StartWith("Could not be checked again completely; the flag stands.");
    }

    [Fact]
    public async Task AFlagOnlyTheOnChainListGave_IsKeptWhileThatListCannotBeAsked_AndLiftedOnlyByAnAnswerItTookPartIn()
    {
        (int fundId, _) = await NewFundAsync();
        const string onChainOnly = "0x00000000000000000000000000000000000000b2";
        Chains.OnChainList.Add(onChainOnly);
        ScreeningCheckDto flagged = await CheckAsync(fundId, onChainOnly);

        // OFAC's own list does not name it, so without the on-chain list the provider has nothing against it.
        Chains.ListFailure = new ScreeningException("Ethereum did not answer.");
        ScreeningCheckDto withoutChain = await ActAsync(flagged.Id, "again");
        int alertsMeanwhile = (await ScreeningAlertsAsync(fundId)).Count;
        Chains.ListFailure = null;
        Chains.OnChainList.Remove(onChainOnly);
        ScreeningCheckDto delisted = await ActAsync(flagged.Id, "again");

        withoutChain.State.Should().Be(ScreeningState.Flagged);
        withoutChain.Review.Should().Be(ReviewState.Open);
        withoutChain.Findings.Should().ContainSingle();
        withoutChain.Actions.Last().Note.Should().StartWith("Could not be checked again completely; the flag stands. On-chain sanctions list: Could not be asked this time");
        alertsMeanwhile.Should().Be(1);
        delisted.State.Should().Be(ScreeningState.Clear);
        delisted.Review.Should().Be(ReviewState.NotNeeded);
        (await ScreeningAlertsAsync(fundId)).Should().BeEmpty();
    }

    [Fact]
    public async Task ATransferThatCannotBeReadAgain_KeepsItsAddresses_AndALaterListingOfOneWaitsUntilItIsFound()
    {
        (int fundId, _) = await NewFundAsync();
        const string later = "0x00000000000000000000000000000000000000da";
        string hash = "0x" + new string('e', 64);
        Chains.Transfers[hash] = new TransferParties(ScreeningNetwork.Evm, "Ethereum", [new TransferParty(Clean.ToLowerInvariant(), "Sender"), new TransferParty(later, "Recipient")], true);
        ScreeningCheckDto transfer = await CheckAsync(fundId, hash);

        Chains.TransferFailure = new ScreeningException("Ethereum did not answer.");
        ScreeningCheckDto unread = await ActAsync(transfer.Id, "again");
        // OFAC lists the recipient. The list is loaded by a check on the web service, which runs nothing again itself.
        Ofac.Listed.Add(new ListedAddress("ETH", later, "LATER LISTED LTD", 60002, "CYBER2"));
        await ReloadListAsync();
        (int Found, int Again, int Failed)? whileDown = await RescreenAsync();
        (int Found, int Again, int Failed)? stillWaiting = await RescreenAsync();
        Chains.TransferFailure = null;
        (int Found, int Again, int Failed)? onceBack = await RescreenAsync();
        (int Found, int Again, int Failed)? nothingLeft = await RescreenAsync();
        ScreeningCheckDto found = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single();

        transfer.State.Should().Be(ScreeningState.Clear);
        unread.State.Should().Be(ScreeningState.CouldNotScreen);
        unread.Parties.Select(p => p.Address).Should().Equal(Clean.ToLowerInvariant(), later);
        // Once the check is found it waits on its own until it can be read.
        whileDown.Should().Be((1, 1, 1));
        stillWaiting.Should().Be((0, 1, 1));
        onceBack.Should().Be((0, 1, 0));
        nothingLeft.Should().BeNull();
        found.State.Should().Be(ScreeningState.Flagged);
        found.Review.Should().Be(ReviewState.Open);
    }

    [Fact]
    public async Task ATransferWithANewlyListedAddress_ThatNoChainKnowsAnyMore_StopsReadingNotListed()
    {
        (int fundId, _) = await NewFundAsync();
        const string later = "0x00000000000000000000000000000000000000db";
        string hash = "0x" + new string('d', 64);
        Chains.Transfers[hash] = new TransferParties(ScreeningNetwork.Evm, "Ethereum", [new TransferParty(later, "Recipient")], true);
        ScreeningCheckDto transfer = await CheckAsync(fundId, hash);

        Chains.Transfers.Clear();
        Ofac.Listed.Add(new ListedAddress("ETH", later, "LATER LISTED LTD", 60003, "CYBER2"));
        await ReloadListAsync();
        await RescreenAsync();
        ScreeningCheckDto after = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single();

        transfer.State.Should().Be(ScreeningState.Clear);
        after.State.Should().Be(ScreeningState.CouldNotScreen);
        after.Parties.Should().ContainSingle().Which.Address.Should().Be(later);
    }

    [Fact]
    public async Task ACheckThatCannotBeRunAgain_StopsWaitingThreeDaysAfterItWasFound_WhateverHasBeenListedSince()
    {
        (int fundId, _) = await NewFundAsync();
        const string later = "0x00000000000000000000000000000000000000dc";
        string hash = "0x" + new string('c', 64);
        Chains.Transfers[hash] = new TransferParties(ScreeningNetwork.Evm, "Ethereum", [new TransferParty(later, "Recipient")], true);
        ScreeningCheckDto transfer = await CheckAsync(fundId, hash);
        Chains.TransferFailure = new ScreeningException("Ethereum did not answer.");
        Ofac.Listed.Add(new ListedAddress("ETH", later, "LATER LISTED LTD", 60004, "CYBER2"));
        await ReloadListAsync();
        await RescreenAsync();

        // OFAC lists something else straight after; that is no reason for this check to wait longer.
        Ofac.Listed.Add(new ListedAddress("ETH", "0x00000000000000000000000000000000000000dd", "ANOTHER LTD", 60005, "CYBER2"));
        await ReloadListAsync();
        (int Found, int Again, int Failed)? stillTrying = await RescreenAsync();
        // Four days on it still cannot be read.
        await AgeAsync(TimeSpan.FromDays(4));
        (int Found, int Again, int Failed)? lastTry = await RescreenAsync();
        (int Found, int Again, int Failed)? after = await RescreenAsync();
        ScreeningCheckDto left = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single();

        stillTrying.Should().Be((0, 1, 1));
        lastTry.Should().Be((0, 1, 1));
        after.Should().BeNull();
        left.State.Should().Be(ScreeningState.CouldNotScreen, "what could not be checked is never left reading \"not listed\"");
    }

    [Fact]
    public async Task ATransferNotReadCompletely_KeepsTheAddressesThatWereRead_SoALaterListingOfOneFlagsIt()
    {
        (int fundId, _) = await NewFundAsync();
        const string later = "0x00000000000000000000000000000000000000de";
        string hash = "0x" + new string('b', 64);
        Chains.Transfers[hash] = new TransferParties(ScreeningNetwork.Evm, "Ethereum", [new TransferParty(Clean.ToLowerInvariant(), "Sender"), new TransferParty(later, "Recipient")], false, "This transaction calls a contract.");
        ScreeningCheckDto partly = await CheckAsync(fundId, hash);

        Ofac.Listed.Add(new ListedAddress("ETH", later, "LATER LISTED LTD", 60006, "CYBER2"));
        await ReloadListAsync();
        (int Found, int Again, int Failed)? rescreened = await RescreenAsync();
        ScreeningCheckDto found = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single();

        partly.State.Should().Be(ScreeningState.CouldNotScreen);
        partly.Summary.Should().Be("This transaction calls a contract. None of the 2 addresses that were read is listed, but it cannot be screened completely.");
        partly.Parties.Select(p => p.Address).Should().Equal(Clean.ToLowerInvariant(), later);
        rescreened.Should().Be((1, 1, 0));
        found.State.Should().Be(ScreeningState.Flagged);
        found.Review.Should().Be(ReviewState.Open);
    }

    [Fact]
    public async Task ACheckSavedJustAfterAListingWasMatched_FromAnAnswerReadJustBeforeIt_IsFoundOnTheNextRound()
    {
        (int fundId, _) = await NewFundAsync();
        const string later = "0x00000000000000000000000000000000000000e1";
        Ofac.Listed.Add(new ListedAddress("ETH", later, "LATER LISTED LTD", 60009, "CYBER2"));
        await ReloadListAsync();
        (int Found, int Again, int Failed)? firstRound = await RescreenAsync();
        // A check that read the list before the load, waited on a chain, and is saved only now.
        using (IServiceScope scope = _app!.Services.CreateScope())
        {
            FtDbContext stored = scope.ServiceProvider.GetRequiredService<FtDbContext>();
            stored.ScreeningChecks.Add(
                new ScreeningCheck
                {
                    FundId = fundId,
                    Kind = ScreeningKind.Address,
                    Network = ScreeningNetwork.Evm,
                    Reference = later,
                    Provider = "Sanctions lists",
                    Summary = "Not on OFAC's SDN list or the on-chain sanctions list.",
                    State = ScreeningState.Clear,
                    RequestedBy = "someone",
                    RequestedAt = DateTimeOffset.UtcNow,
                    CheckedAt = DateTimeOffset.UtcNow,
                }
            );
            await stored.SaveChangesAsync();
        }

        (int Found, int Again, int Failed)? nextRound = await RescreenAsync();
        ScreeningCheckDto corrected = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single();
        // The listing counts as dealt with only once it has been matched an hour after it was loaded.
        bool waitsWhileFresh = await PendingAsync();
        await AgeAsync(TimeSpan.FromHours(2));
        await RescreenAsync();
        bool waitsOnceSettled = await PendingAsync();

        firstRound.Should().BeNull();
        nextRound.Should().Be((1, 1, 0));
        corrected.State.Should().Be(ScreeningState.Flagged);
        waitsWhileFresh.Should().BeTrue();
        waitsOnceSettled.Should().BeFalse();
    }

    [Fact]
    public async Task AFindingOfASourceThatCannotBeAsked_IsKeptBesideWhatTheOthersFind_AndIsNotNewWhenTheSourceIsBack()
    {
        (int fundId, _) = await NewFundAsync();
        const string onChainOnly = "0x00000000000000000000000000000000000000b3";
        string hash = "0x" + new string('9', 64);
        Chains.OnChainList.Add(onChainOnly);
        Chains.Transfers[hash] = new TransferParties(ScreeningNetwork.Evm, "Ethereum", [new TransferParty(Lazarus.ToLowerInvariant(), "Sender"), new TransferParty(onChainOnly, "Recipient")], true);
        ScreeningCheckDto both = await CheckAsync(fundId, hash);
        await ActAsync(both.Id, "escalate", new { note = "Reported." });

        Chains.ListFailure = new ScreeningException("Ethereum did not answer.");
        ScreeningCheckDto withoutChain = await ActAsync(both.Id, "again");
        Chains.ListFailure = null;
        ScreeningCheckDto chainBack = await ActAsync(both.Id, "again");

        both.Findings.Should().HaveCount(2);
        withoutChain.Findings.Select(f => f.Address).Should().BeEquivalentTo(Lazarus.ToLowerInvariant(), onChainOnly);
        withoutChain.Parties.Should().OnlyContain(p => p.Listed);
        withoutChain.Summary.Should().EndWith("An earlier finding is kept: On-chain sanctions list could not be asked this time.");
        withoutChain.Review.Should().Be(ReviewState.Escalated);
        chainBack.Findings.Should().HaveCount(2);
        chainBack.Review.Should().Be(ReviewState.Escalated, "nothing was found that was not there when it was decided");
    }

    [Fact]
    public async Task ADecidedFlag_IsOpenedAgainWhenAnotherPartyIsListed_AndNotWhenNothingNewIsFound()
    {
        (int fundId, _) = await NewFundAsync();
        const string later = "0x00000000000000000000000000000000000000df";
        string hash = "0x" + new string('a', 64);
        Chains.Transfers[hash] = new TransferParties(ScreeningNetwork.Evm, "Ethereum", [new TransferParty(Lazarus.ToLowerInvariant(), "Sender"), new TransferParty(later, "Recipient")], true);
        ScreeningCheckDto flagged = await CheckAsync(fundId, hash);
        await ActAsync(flagged.Id, "escalate", new { note = "Reported." });

        ScreeningCheckDto sameAgain = await ActAsync(flagged.Id, "again");
        int alertsWhileDecided = (await ScreeningAlertsAsync(fundId)).Count;
        Ofac.Listed.Add(new ListedAddress("ETH", later, "LATER LISTED LTD", 60007, "CYBER2"));
        await ReloadListAsync();
        (int Found, int Again, int Failed)? rescreened = await RescreenAsync();
        ScreeningCheckDto reopened = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single();

        sameAgain.Review.Should().Be(ReviewState.Escalated, "the decision covers what was found when it was made");
        alertsWhileDecided.Should().Be(0);
        rescreened.Should().Be((1, 1, 0));
        reopened.Findings.Select(f => f.Entity).Should().BeEquivalentTo("LAZARUS GROUP", "LATER LISTED LTD");
        reopened.Review.Should().Be(ReviewState.Open);
        reopened.ReviewedBy.Should().BeNull();
        reopened.Actions.Last().Kind.Should().Be(ScreeningActionKind.ResultChanged);
        (await ScreeningAlertsAsync(fundId)).Should().ContainSingle();
    }

    [Fact]
    public async Task ALoadOvertakenByANewerOne_IsDropped_AndDoesNotTakeAwayWhatTheNewerOneAdded()
    {
        const string newer = "0x00000000000000000000000000000000000000e0";
        ListRefresh? overtaking = null;
        // A slow download of the file as it was. While it is on its way OFAC lists an address, and another process loads that.
        Ofac.DuringDownload = async () =>
        {
            Ofac.Listed.Add(new ListedAddress("ETH", newer, "NEWLY LISTED LTD", 60008, "CYBER2"));
            overtaking = await ReloadListAsync();
        };

        ListRefresh overtaken = await ReloadListAsync();
        using IServiceScope scope = _app!.Services.CreateScope();
        bool stillListed = await scope.ServiceProvider.GetRequiredService<FtDbContext>().SanctionedAddresses.AnyAsync(a => a.AddressKey == newer);

        overtaking!.Loaded.Should().BeTrue();
        overtaking.NewKeys.Should().Equal(newer);
        overtaken.Loaded.Should().BeFalse();
        overtaken.Error.Should().Be(SanctionsListStore.LoadedElsewhere);
        stillListed.Should().BeTrue();
    }

    [Fact]
    public async Task TwoDecisionsOnOneReviewAtTheSameMoment_OnlyOneIsRecorded()
    {
        (int fundId, _) = await NewFundAsync();
        ScreeningCheckDto flagged = await CheckAsync(fundId, Lazarus);
        ScreeningCheckDto other = await CheckAsync(fundId, Lazarus);

        // Through the service: whichever arrives second is refused, whether it read the review before or after the first was saved.
        HttpResponseMessage[] answers = await Task.WhenAll(
            _admin.PostAsJsonAsync($"/api/screenings/{flagged.Id}/clear", new { note = "Our own cold wallet, mislabelled." }, Json),
            _admin.PostAsJsonAsync($"/api/screenings/{flagged.Id}/escalate", new { note = "To the compliance officer." }, Json)
        );
        ScreeningCheckDto decided = (await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings")).Checks.Single(c => c.Id == flagged.Id);
        // And underneath: a save made from a copy read before someone else's decision does not go through.
        using IServiceScope scope = _app!.Services.CreateScope();
        FtDbContext stored = scope.ServiceProvider.GetRequiredService<FtDbContext>();
        ScreeningCheck stale = await stored.ScreeningChecks.SingleAsync(c => c.Id == other.Id);
        await ActAsync(other.Id, "escalate");
        stale.Review = ReviewState.Cleared;
        Func<Task> save = () => stored.SaveChangesAsync();

        answers.Select(a => a.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        decided.Actions.Count(a => a.Kind is ScreeningActionKind.Cleared or ScreeningActionKind.Escalated).Should().Be(1);
        await save.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task ChecksThatFinishTogether_GiveTheFundOneRuleForFlaggedChecks_AndAWalletOneCheck()
    {
        (int fundId, int managerId) = await NewFundAsync();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => CheckAsync(fundId, Lazarus)));
        ConnectionDto wallet = await AddWalletAsync(managerId, Clean);
        using IServiceScope scope = _app!.Services.CreateScope();
        FtDbContext stored = scope.ServiceProvider.GetRequiredService<FtDbContext>();
        stored.ScreeningChecks.Add(
            new ScreeningCheck
            {
                FundId = fundId,
                ConnectionId = wallet.Id,
                Kind = ScreeningKind.Address,
                Network = ScreeningNetwork.Evm,
                Reference = Clean,
                Provider = "Sanctions lists",
                Summary = "A second process that found no check for this wallet.",
                Automatic = true,
                RequestedAt = DateTimeOffset.UtcNow,
            }
        );
        Func<Task> second = () => stored.SaveChangesAsync();

        (await Get<AlertRulesDto>($"/api/funds/{fundId}/alert-rules")).Rules.Should().ContainSingle(r => r.Metric == AlertMetric.FlaggedChecksWaitingForReview);
        await second.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task ConnectedWallets_AreAlwaysOnThePage_HoweverManyFlagsWait_AndALongNameDoesNotStopTheCheck()
    {
        NewFundRequest request = new($"Fund {Guid.NewGuid():N}", null, [new NewSleeveRequest("Directional", MandateType.Directional, [new NewManagerRequest(new string('M', 200), 1_000_000m)])]);
        int fundId = (await (await _admin.PostAsJsonAsync("/api/funds", request, Json)).Content.ReadFromJsonAsync<FundCreatedDto>(Json))!.Id;
        int managerId = (await Get<ConnectionsDto>($"/api/funds/{fundId}/connections")).Managers.Single().Id;
        Wallet.SnapshotsByKey[Clean] = new VenueSnapshot(DateTimeOffset.UtcNow, [new VenuePosition(InstrumentType.Cash, "USDC", 1_000m, 1m)], 1_000m);
        HttpResponseMessage connected = await _admin.PostAsJsonAsync("/api/connections", new AddConnectionRequest(managerId, Venue.EvmWallet, new string('L', 100), Clean, null, null), Json);
        using (IServiceScope scope = _app!.Services.CreateScope())
        {
            FtDbContext stored = scope.ServiceProvider.GetRequiredService<FtDbContext>();
            stored.ScreeningChecks.AddRange(
                Enumerable
                    .Range(0, ScreeningService.MaxListed + 1)
                    .Select(i => new ScreeningCheck
                    {
                        FundId = fundId,
                        Kind = ScreeningKind.Address,
                        Network = ScreeningNetwork.Evm,
                        Reference = $"0x{i:x40}",
                        Provider = "Sanctions lists",
                        Summary = "Listed.",
                        State = ScreeningState.Flagged,
                        Sanctioned = true,
                        Review = ReviewState.Open,
                        RequestedBy = "someone",
                        RequestedAt = DateTimeOffset.UtcNow,
                        CheckedAt = DateTimeOffset.UtcNow,
                    })
            );
            await stored.SaveChangesAsync();
        }

        ScreeningPageDto page = await Get<ScreeningPageDto>($"/api/funds/{fundId}/screenings");

        connected.StatusCode.Should().Be(HttpStatusCode.OK, await connected.Content.ReadAsStringAsync());
        page.Truncated.Should().BeTrue();
        page.Checks.Should().HaveCount(ScreeningService.MaxListed + 1);
        ScreeningCheckDto wallet = page.Checks.Single(c => c.Automatic);
        wallet.State.Should().Be(ScreeningState.Clear);
        wallet.Subject.Should().HaveLength(300).And.StartWith("MMMM").And.EndWith("LLLL");
    }

    [Fact]
    public async Task AListThatComesBackImplausiblyShort_IsNotTakenForTheList()
    {
        Ofac.Listed.AddRange(Enumerable.Range(0, 10).Select(i => new ListedAddress("ETH", $"0x{i:x40}", "TEN ADDRESSES LTD", 70000, null)));
        await ReloadListAsync();
        Ofac.Listed.RemoveRange(2, 10);

        ListRefresh shorter = await ReloadListAsync();
        Ofac.Listed.Clear();
        ListRefresh empty = await ReloadListAsync();
        using IServiceScope scope = _app!.Services.CreateScope();
        int kept = await scope.ServiceProvider.GetRequiredService<FtDbContext>().SanctionedAddresses.CountAsync();

        shorter.Loaded.Should().BeFalse();
        shorter.Error.Should().Be("The list came back with 2 addresses where 12 were expected; the copy was kept.");
        empty.Loaded.Should().BeFalse();
        kept.Should().Be(12);
    }

    [Fact]
    public async Task TheRuleForFlaggedChecks_CountsWholeChecksForAFundOnly()
    {
        (int fundId, _) = await NewFundAsync();
        int sleeveId = (await Get<AlertRulesDto>($"/api/funds/{fundId}/alert-rules")).Scopes.First(s => s.Kind == AlertScopeKind.Sleeve).Id;

        HttpResponseMessage forSleeve = await _admin.PostAsJsonAsync($"/api/funds/{fundId}/alert-rules", new SaveAlertRuleRequest(AlertScopeKind.Sleeve, sleeveId, AlertMetric.FlaggedChecksWaitingForReview, AlertOperator.Above, 0m, AlertSeverity.Critical, true), Json);
        HttpResponseMessage half = await _admin.PostAsJsonAsync($"/api/funds/{fundId}/alert-rules", new SaveAlertRuleRequest(AlertScopeKind.Fund, fundId, AlertMetric.FlaggedChecksWaitingForReview, AlertOperator.Above, 0.5m, AlertSeverity.Critical, true), Json);
        HttpResponseMessage whole = await _admin.PostAsJsonAsync($"/api/funds/{fundId}/alert-rules", new SaveAlertRuleRequest(AlertScopeKind.Fund, fundId, AlertMetric.FlaggedChecksWaitingForReview, AlertOperator.Above, 2m, AlertSeverity.Warning, true), Json);
        await CheckAsync(fundId, Lazarus);

        forSleeve.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        half.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        whole.StatusCode.Should().Be(HttpStatusCode.OK, await whole.Content.ReadAsStringAsync());
        (await whole.Content.ReadFromJsonAsync<AlertRuleDto>(Json))!.Description.Should().Be("Flagged screening checks waiting for review above 2");
        // The fund already has its own rule for this, so none is added, and one flagged check is not above two.
        (await Get<AlertRulesDto>($"/api/funds/{fundId}/alert-rules")).Rules.Should().ContainSingle(r => r.Metric == AlertMetric.FlaggedChecksWaitingForReview);
        (await ScreeningAlertsAsync(fundId)).Should().BeEmpty();
    }
}
