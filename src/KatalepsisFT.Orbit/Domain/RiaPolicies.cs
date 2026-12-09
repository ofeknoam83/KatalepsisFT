// Copied from Katalepsis Horizen.Ria/Domain/RiaPolicies.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Domain;

/// <summary>Firm-level investment policy, stored as JSON in <see cref="RiaFirm.PolicyJson"/>.</summary>
public sealed class RiaPolicy
{
    /// <summary>Model codes this RIA may subscribe accounts to. Empty means none yet.</summary>
    public List<string> ApprovedModelCodes { get; set; } = new();

    /// <summary>Assets that may never be bought for this RIA's accounts.</summary>
    public List<string> RestrictedAssets { get; set; } = new();

    /// <summary>Maximum weight of any single non-cash asset, 0..1.</summary>
    public decimal MaxWeightPerAsset { get; set; } = 0.6m;

    /// <summary>Orders above this notional need the RIA's explicit OK (recorded as an approval comment).</summary>
    public decimal MaxOrderUsdWithoutRiaApproval { get; set; } = 250_000m;
    public bool DerivativesAllowed { get; set; }
    public bool OptionsAllowed { get; set; }
}

/// <summary>Account-level restrictions, stored as JSON in <see cref="RiaAccount.RestrictionsJson"/>.</summary>
public sealed class RiaAccountRestrictions
{
    public List<string> ExcludedAssets { get; set; } = new();

    /// <summary>Per-asset maximum weight overrides, 0..1 (e.g. "SOL": 0.05).</summary>
    public Dictionary<string, decimal> MaxWeights { get; set; } = new();

    /// <summary>
    /// Added here: when the client's own index rules were last set. A change of rules is a reason to rebuild the
    /// client's index at once, whatever the index's calendar says (see Execution/AccountEvaluator.cs).
    /// </summary>
    public DateTime? ChangedAt { get; set; }
}
