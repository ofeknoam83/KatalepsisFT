// Copied from Katalepsis Rest/Controllers/Ria/RiaRequestBodies.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;

namespace KatalepsisFT.Web.Orbit;

// Request bodies of design §3 that carry more than the route ids. Enums bind from their names (e.g. "Live").

public sealed record RiaCommentBody(string? Comment);

public sealed record RiaReasonBody(string? Reason);

public sealed record RiaModeBody(ExecutionMode Mode);

public sealed record RiaProposalKindBody(ProposalKind Kind);

public sealed record RiaLinkWalletBody(int WalletId, WalletRole Role);

public sealed record RiaSubscriptionBody(int ModelId);

public sealed record RiaModelVersionBody(ModelDefinition? Definition, string? ChangeNote);
