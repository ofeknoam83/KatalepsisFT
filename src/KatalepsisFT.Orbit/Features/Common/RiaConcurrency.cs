// Copied from Katalepsis Horizen.Ria/Features/Common/RiaConcurrency.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KatalepsisFT.Orbit.Features.Common;

/// <summary>
/// Proposals carry an optimistic-concurrency token (<see cref="Domain.RiaProposal.Revision"/>). A handler that loses the
/// race against an approval, an edit, a cancel or the executor's claim answers a conflict instead of a server error.
/// </summary>
internal static class RiaConcurrency
{
    public const string ProposalChanged =
        "The proposal changed while this request ran (approved, cancelled, edited or picked up by the executor); reload it and try again.";

    /// <summary>Saves the pending changes; null when they were written, the conflict to return when the token check failed.</summary>
    public static async Task<IRequestEvent?> TrySaveAsync(RiaDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            return new ConflictEvent(ProposalChanged);
        }
    }
}
