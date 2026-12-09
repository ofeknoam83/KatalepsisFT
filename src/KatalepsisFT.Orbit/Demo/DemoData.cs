// Copied from Katalepsis Horizen.Ria/Demo/DemoData.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;

namespace KatalepsisFT.Orbit.Demo;

internal enum DemoDrift
{
    InBand,
    AtEdge,
    OutOfBand,
}

internal sealed record DemoAccountSpec(
    string Name,
    RiaAccountType Type,
    string Custodian,
    string? ModelCode,
    decimal StartNavUsd,
    DemoDrift Drift
);

internal sealed record DemoFirmSpec(
    string Name,
    string LegalName,
    string CrdNumber,
    string ContactName,
    string ContactEmail,
    decimal PlatformFeeBps,
    bool DerivativesAllowed,
    bool OptionsAllowed,
    IReadOnlyList<string> RestrictedAssets,
    IReadOnlyList<DemoAccountSpec> Accounts
);

/// <summary>Fictional firms, clients and custodians for the demo. Contact addresses use the reserved example.com domain.</summary>
internal static class DemoData
{
    public const int Weeks = 78;
    public const string DemoMakerName = "demo.pm";
    public const string DemoCheckerName = "demo.checker";

    /// <summary>Negative ids never collide with real users and let any real user act as checker on demo proposals.</summary>
    public const int DemoMakerUserId = -1;
    public const int DemoCheckerUserId = -2;

    public static readonly IReadOnlyList<DemoFirmSpec> Firms =
    [
        new(
            "Harbor Lane Wealth",
            "Harbor Lane Wealth LLC",
            "DEMO-0001",
            "Avery Holloway",
            "ops@harborlane.example.com",
            25m,
            DerivativesAllowed: false,
            OptionsAllowed: true,
            ["DOGE"],
            [
                new("Okafor Family Trust", RiaAccountType.Trust, "Granite Trust Custody", "core-balanced", 4_850_000m, DemoDrift.InBand),
                new("Lindqvist Rollover IRA", RiaAccountType.Ira, "Granite Trust Custody", "core-conservative", 1_240_000m, DemoDrift.OutOfBand),
                new("Marchetti Joint Account", RiaAccountType.Joint, "Meridian Digital Custody", "btc-eth-70-30", 2_310_000m, DemoDrift.InBand),
                new("Hollis Charitable Foundation", RiaAccountType.Entity, "Meridian Digital Custody", "top10-cap", 7_600_000m, DemoDrift.InBand),
                new("Tanaka Individual", RiaAccountType.Individual, "Granite Trust Custody", "btc-covered-call", 960_000m, DemoDrift.InBand),
                new("Brennan Holdings LLC", RiaAccountType.Entity, "Meridian Digital Custody", "bitcoin-collar", 3_150_000m, DemoDrift.InBand),
            ]
        ),
        new(
            "Northfield Advisors",
            "Northfield Advisors LP",
            "DEMO-0002",
            "Jordan Achterberg",
            "trading@northfield.example.com",
            30m,
            DerivativesAllowed: true,
            OptionsAllowed: false,
            [],
            [
                new("Asante Individual", RiaAccountType.Individual, "Bluestone Qualified Custody", "crypto-trend", 1_780_000m, DemoDrift.InBand),
                new("Whitcombe Family Office", RiaAccountType.Entity, "Bluestone Qualified Custody", "risk-parity-majors", 12_400_000m, DemoDrift.InBand),
                new("Delacroix Trust", RiaAccountType.Trust, "Bluestone Qualified Custody", "top20-equal", 3_900_000m, DemoDrift.OutOfBand),
                new("Rasmussen IRA", RiaAccountType.Ira, "Granite Trust Custody", "btc-basis-yield", 5_250_000m, DemoDrift.InBand),
                new("Kowalczyk Joint Account", RiaAccountType.Joint, "Granite Trust Custody", "hedged-core", 2_050_000m, DemoDrift.AtEdge),
                new("Northfield House Account", RiaAccountType.House, "Bluestone Qualified Custody", "vol-targeted-core", 640_000m, DemoDrift.InBand),
            ]
        ),
        new(
            "Cedar Ridge Partners",
            "Cedar Ridge Partners Inc.",
            "DEMO-0003",
            "Morgan Ellery",
            "desk@cedarridge.example.com",
            20m,
            DerivativesAllowed: true,
            OptionsAllowed: true,
            ["DOGE", "SHIB"],
            [
                new("Iverson Family Trust", RiaAccountType.Trust, "Meridian Digital Custody", "bitcoin-first", 3_480_000m, DemoDrift.OutOfBand),
                new("Mbeki Individual", RiaAccountType.Individual, "Meridian Digital Custody", "smart-contract-platforms", 870_000m, DemoDrift.InBand),
                new("Castellanos Holdings LLC", RiaAccountType.Entity, "Bluestone Qualified Custody", "eth-basis-yield", 4_120_000m, DemoDrift.InBand),
                new("Sorensen Rollover IRA", RiaAccountType.Ira, "Granite Trust Custody", "core-tail-hedge", 2_760_000m, DemoDrift.InBand),
                new("Abernathy Joint Account", RiaAccountType.Joint, "Meridian Digital Custody", "defi-blue-chips", 1_150_000m, DemoDrift.InBand),
                new("Nakamura Endowment", RiaAccountType.Entity, "Bluestone Qualified Custody", null, 1_500_000m, DemoDrift.InBand),
            ]
        ),
    ];
}
